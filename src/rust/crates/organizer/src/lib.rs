//! Folder organizer.
//!
//! [`plan`] is a dry run: it lists every proposed move, every file that will be
//! left alone and why, and resolves name collisions by renaming. Nothing on
//! disk changes. [`apply`] re-validates each approved move, records the batch
//! in the journal before touching anything, and never overwrites a file.
//! [`undo`] moves files back only when they are unchanged and their original
//! name is still free.
//!
//! The organizer scans one folder. Media sorts can opt into bounded subfolder
//! traversal, excluding output folders and linked or protected directories.
//!
//! Photo and video sorting is the same plan with [`PlanRequest::media`] set:
//! only that kind of file moves, into date folders built from the date it was
//! taken or recorded (see [`media`]), or its last-write date when the file
//! does not say.

pub mod category;
mod duplicates;
pub mod media;
mod pairing;

use std::collections::{HashMap, HashSet};
use std::fs::{self, Metadata};
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};

use cleanup_core::files::LockedFile;
use cleanup_core::paths::{
    DirectoryGuard, KnownFolder, describe_file_error, is_drive_root, is_plain_absolute, is_within,
    known_folder, same_path,
};
use cleanup_core::time::civil_from_days;
use cleanup_core::{CoreError, ErrorCode, Result};
use cleanup_operations::{
    BatchKind, Event, FileIdentity, Journal, MoveOutcome, PlannedMove, UndoOutcome, new_batch_id,
    organize_batch,
};
use serde::{Deserialize, Serialize};
use windows_sys::Win32::Foundation::{FILETIME, SYSTEMTIME};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS,
    FILE_ATTRIBUTE_RECALL_ON_OPEN, FILE_ATTRIBUTE_REPARSE_POINT, FILE_ATTRIBUTE_SYSTEM,
};
use windows_sys::Win32::System::Time::{FileTimeToSystemTime, SystemTimeToTzSpecificLocalTimeEx};

use crate::category::{categorize, is_partial_download, is_shortcut, simple_group};
use crate::media::{CaptureDate, CaptureTime, MediaKind, capture_time, filename_time};

const MAX_FILES: usize = 20_000;
/// Photo and video sorts keep only media and their sidecars, so a folder
/// such as Downloads can hold many other files. This still bounds the walk.
const MAX_MEDIA_WALK: usize = 1_000_000;
const MAX_MEDIA_DEPTH: usize = 8;
static FILE_OPERATIONS: std::sync::Mutex<()> = std::sync::Mutex::new(());
const MONTHS: [&str; 12] = [
    "January",
    "February",
    "March",
    "April",
    "May",
    "June",
    "July",
    "August",
    "September",
    "October",
    "November",
    "December",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum GroupBy {
    /// Four folders: Doc, Media, Binary, and Others.
    Simple,
    Type,
    Extension,
    Date,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum DateFolders {
    #[default]
    None,
    Year,
    Month,
    YearMonth,
    YearMonthDay,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct PlanRequest {
    pub source: String,
    pub group_by: GroupBy,
    #[serde(default)]
    pub date_folders: DateFolders,
    /// Folder that receives the grouped folders; defaults to `source`.
    #[serde(default)]
    pub destination: Option<String>,
    #[serde(default)]
    pub match_extension: Option<String>,
    #[serde(default)]
    pub match_category: Option<String>,
    #[serde(default)]
    pub skip_collisions: bool,
    /// Sort only photos or only videos, by capture date. Requires [`GroupBy::Date`].
    #[serde(default)]
    pub media: Option<MediaKind>,
    #[serde(default)]
    pub include_subfolders: bool,
    #[serde(default)]
    pub screenshots_folder: bool,
    #[serde(default)]
    pub rename_by_date: bool,
    #[serde(default)]
    pub find_duplicates: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum DateSource {
    Metadata,
    Name,
    Modified,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum OperationKind {
    Move,
    Duplicate,
}

#[derive(Debug, Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlanProgress {
    pub stage: &'static str,
    pub completed: usize,
    pub total: usize,
    pub processed_bytes: u64,
    pub total_bytes: u64,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlannedOperation {
    pub id: u32,
    pub source: String,
    pub destination: String,
    pub file_name: String,
    pub destination_folder: String,
    pub size_bytes: u64,
    pub modified: String,
    pub renamed: bool,
    pub identity: Option<FileIdentity>,
    /// Date taken or recorded, `YYYY-MM-DD`, when a media sort read one.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub captured: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub date_source: Option<DateSource>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub taken_at: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub relative_folder: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub companion_of: Option<u32>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub companion_ids: Vec<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub duplicate_of: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub kind: Option<OperationKind>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SkippedFile {
    pub file_name: String,
    pub path: String,
    pub reason: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Plan {
    pub source: String,
    pub destination: String,
    pub operations: Vec<PlannedOperation>,
    pub skipped: Vec<SkippedFile>,
    pub total_bytes: u64,
    pub folder_count: usize,
    pub renamed_count: usize,
    /// Files a media sort leaves alone because they are another kind of file.
    pub other_files: usize,
    pub duplicate_count: usize,
    pub duplicate_bytes: u64,
    pub include_subfolders: bool,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ApplyOperation {
    pub id: u32,
    pub source: String,
    pub destination: String,
    pub identity: Option<FileIdentity>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub companion_of: Option<u32>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub companion_ids: Vec<u32>,
}

impl From<&PlannedOperation> for ApplyOperation {
    fn from(operation: &PlannedOperation) -> Self {
        Self {
            id: operation.id,
            source: operation.source.clone(),
            destination: operation.destination.clone(),
            identity: operation.identity,
            companion_of: operation.companion_of,
            companion_ids: operation.companion_ids.clone(),
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ApplyRequest {
    pub source: String,
    pub destination: String,
    pub title: String,
    pub journal_directory: String,
    pub operations: Vec<ApplyOperation>,
    #[serde(default)]
    pub include_subfolders: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Failure {
    pub file_name: String,
    pub reason: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ApplyResult {
    pub batch_id: String,
    pub moved: usize,
    pub failed: usize,
    pub failures: Vec<Failure>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct UndoRequest {
    pub journal_directory: String,
    pub batch_id: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UndoResult {
    pub restored: usize,
    pub conflicts: Vec<Failure>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Locations {
    pub downloads: Option<String>,
    pub desktop: Option<String>,
    pub documents: Option<String>,
    pub pictures: Option<String>,
    pub videos: Option<String>,
}

pub fn locations() -> Locations {
    let text = |f| known_folder(f).map(|p| p.to_string_lossy().into_owned());
    Locations {
        downloads: text(KnownFolder::Downloads),
        desktop: text(KnownFolder::Desktop),
        documents: text(KnownFolder::Documents),
        pictures: text(KnownFolder::Pictures),
        videos: text(KnownFolder::Videos),
    }
}

/// Rejects anything other than an ordinary local folder outside Windows,
/// program, and application-data locations.
pub fn validate_folder(path: &str) -> Result<PathBuf> {
    validate_root(path, &protected_sort_roots())
}

fn validate_root(path: &str, protected: &[PathBuf]) -> Result<PathBuf> {
    let folder = PathBuf::from(path.trim());
    if !is_plain_absolute(&folder) {
        return Err(CoreError::invalid("Choose a folder on a local drive."));
    }
    let _guard = DirectoryGuard::parents(&folder).map_err(CoreError::rejected)?;
    let metadata = fs::symlink_metadata(&folder)
        .map_err(|_| CoreError::new(ErrorCode::NotFound, "That folder doesn't exist."))?;
    if !metadata.is_dir() || metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err(CoreError::rejected(
            "Choose a regular folder, not a link to another location.",
        ));
    }
    // Resolve 8.3 aliases before comparing against sensitive/install roots.
    let canonical = fs::canonicalize(&folder)
        .map_err(|_| CoreError::rejected("The folder cannot be resolved safely."))?;
    let text = canonical.to_string_lossy();
    let folder = PathBuf::from(text.strip_prefix(r"\\?\").unwrap_or(&text));
    if is_drive_root(&folder) {
        return Err(CoreError::rejected(
            "Choose a folder rather than a whole drive.",
        ));
    }
    if is_protected(&folder, protected) {
        return Err(CoreError::rejected(
            "cleanup doesn't organize Windows, program, app data or installed application folders.",
        ));
    }
    if known_folder(KnownFolder::Profile).is_some_and(|p| same_path(&folder, &p)) {
        return Err(CoreError::rejected(
            "Choose a folder inside your user folder rather than the user folder itself.",
        ));
    }
    Ok(folder)
}

fn protected_sort_roots() -> Vec<PathBuf> {
    use KnownFolder::*;
    let mut roots: Vec<PathBuf> = [
        Windows,
        ProgramFiles,
        ProgramFilesX86,
        ProgramFilesCommon,
        ProgramData,
        RoamingAppData,
        LocalAppData,
    ]
    .into_iter()
    .filter_map(known_folder)
    .collect();
    cleanup_discovery::scan(
        &cleanup_discovery::ScanOptions {
            include_msix: false,
            batch_size: 200,
        },
        &mut |batch| {
            roots.extend(
                batch
                    .into_iter()
                    .filter_map(|app| app.install_location)
                    .map(PathBuf::from)
                    .filter(|path| is_plain_absolute(path)),
            )
        },
        &|| false,
    );
    roots
}

fn is_protected(path: &Path, protected: &[PathBuf]) -> bool {
    protected.iter().any(|root| is_within(path, root))
}

/// Why a file is left alone, or `None` if it may be organized.
fn skip_reason(metadata: &Metadata, extension: &str) -> Option<&'static str> {
    let attributes = metadata.file_attributes();
    if attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        Some("Link to another location")
    } else if attributes & (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM) != 0 {
        Some("Hidden or system file")
    } else if attributes
        & (FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
            | FILE_ATTRIBUTE_RECALL_ON_OPEN
            | FILE_ATTRIBUTE_OFFLINE)
        != 0
    {
        Some("Online-only cloud file; moving it would download it")
    } else if is_partial_download(extension) {
        Some("Download still in progress")
    } else if is_shortcut(extension) {
        Some("Shortcut")
    } else {
        None
    }
}

/// Convert using the time-zone rules in effect on the date of the file.
fn local_calendar(utc: u64) -> Option<SYSTEMTIME> {
    let file_time = FILETIME {
        dwLowDateTime: utc as u32,
        dwHighDateTime: (utc >> 32) as u32,
    };
    let mut universal = SYSTEMTIME::default();
    let mut local = SYSTEMTIME::default();
    // SAFETY: valid pointers to initialized structures. A null time-zone
    // pointer selects the current Windows dynamic time zone.
    unsafe {
        if FileTimeToSystemTime(&file_time, &mut universal) == 0 {
            return None;
        }
        if SystemTimeToTzSpecificLocalTimeEx(std::ptr::null(), &universal, &mut local) == 0 {
            return Some(universal);
        }
    }
    Some(local)
}

fn local_date(utc: u64) -> (i64, u32, u32) {
    local_calendar(utc).map_or_else(
        || {
            let seconds = (utc / 10_000_000) as i64 - 11_644_473_600;
            civil_from_days(seconds.div_euclid(86_400))
        },
        |time| {
            (
                i64::from(time.wYear),
                u32::from(time.wMonth),
                u32::from(time.wDay),
            )
        },
    )
}

fn local_capture_time(utc: u64) -> Option<CaptureTime> {
    let time = local_calendar(utc)?;
    Some(CaptureTime {
        date: CaptureDate::new(
            i64::from(time.wYear),
            u32::from(time.wMonth),
            u32::from(time.wDay),
        )?,
        time: Some((
            u32::from(time.wHour),
            u32::from(time.wMinute),
            u32::from(time.wSecond),
        )),
    })
}

fn date_folder(kind: DateFolders, year: i64, month: u32, day: u32) -> Option<String> {
    let month_name = format!("{month:02} - {}", MONTHS[(month as usize).clamp(1, 12) - 1]);
    match kind {
        DateFolders::None => None,
        DateFolders::Year => Some(year.to_string()),
        DateFolders::Month => Some(month_name),
        DateFolders::YearMonth => Some(format!(r"{year}\{month_name}")),
        DateFolders::YearMonthDay => Some(format!(
            r"{year}\{month_name}\{year:04}-{month:02}-{day:02}"
        )),
    }
}

fn relative_folder(
    request: &PlanRequest,
    extension: &str,
    (year, month, day): (i64, u32, u32),
) -> String {
    let dates = date_folder(request.date_folders, year, month, day);
    match request.group_by {
        GroupBy::Simple => join(simple_group(extension).folder_name().to_owned(), dates),
        GroupBy::Type => join(categorize(extension).folder_name().to_owned(), dates),
        GroupBy::Extension => join(
            if extension.is_empty() {
                "No extension".to_owned()
            } else {
                extension.to_ascii_uppercase()
            },
            dates,
        ),
        GroupBy::Date => dates.unwrap_or_else(|| {
            date_folder(DateFolders::YearMonth, year, month, day).unwrap_or_default()
        }),
    }
}

fn is_screenshot(name: &str) -> bool {
    let name = name.to_ascii_lowercase();
    [
        "screenshot",
        "screen shot",
        "screen recording",
        "screenrecord",
    ]
    .iter()
    .any(|prefix| name.starts_with(prefix))
}

fn filename_stem(path: &Path) -> &str {
    path.file_stem()
        .and_then(|stem| stem.to_str())
        .unwrap_or_default()
}

fn next_year() -> i64 {
    civil_from_days((cleanup_core::time::unix_millis_now() / 86_400_000) as i64).0 + 1
}

fn join(first: String, second: Option<String>) -> String {
    match second {
        Some(second) => format!(r"{first}\{second}"),
        None => first,
    }
}

fn extension(path: &Path) -> String {
    path.extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_lowercase()
}

struct SortFile {
    path: PathBuf,
    name: String,
    identity: FileIdentity,
}

impl SortFile {
    fn inspect(
        path: &Path,
        metadata: &Metadata,
        capture_extension: Option<&str>,
    ) -> std::result::Result<(Self, Option<CaptureTime>), String> {
        if !is_plain_absolute(path) || path.to_str().is_none() {
            return Err("Windows cannot safely use this file name.".into());
        }
        if let Some(reason) = skip_reason(metadata, &extension(path)) {
            return Err(reason.into());
        }
        let file = LockedFile::open(path).map_err(|error| error.message)?;
        let current = file
            .metadata()
            .map_err(|error| describe_file_error(error.raw_os_error().unwrap_or(5) as u32))?;
        if let Some(reason) = skip_reason(&current, &extension(path)) {
            return Err(reason.into());
        }
        if !current.is_file() {
            return Err("This entry is no longer a regular file.".into());
        }
        let identity = file.identity().map_err(|error| error.message)?;
        let capture = capture_extension
            .and_then(|ext| capture_time(&mut file.reader(), ext, local_capture_time));
        Ok((
            Self {
                path: path.to_path_buf(),
                name: path
                    .file_name()
                    .unwrap_or_default()
                    .to_string_lossy()
                    .into_owned(),
                identity,
            },
            capture,
        ))
    }
}

struct Asset {
    files: Vec<SortFile>,
    capture: Option<CaptureTime>,
    date_source: DateSource,
}

impl Asset {
    fn primary(&self) -> &SortFile {
        &self.files[0]
    }
}

fn matches_rule(request: &PlanRequest, extension: &str) -> bool {
    !request.match_extension.as_ref().is_some_and(|wanted| {
        !extension.eq_ignore_ascii_case(wanted.trim().trim_start_matches('.'))
    }) && !request.match_category.as_ref().is_some_and(|wanted| {
        let group = if request.group_by == GroupBy::Simple {
            simple_group(extension).folder_name()
        } else {
            categorize(extension).folder_name()
        };
        !group.eq_ignore_ascii_case(wanted)
    })
}

fn inspect_assets(
    request: &PlanRequest,
    source: &Path,
    entries: &[(PathBuf, Metadata)],
    skipped: &mut Vec<SkippedFile>,
    cancel: &dyn Fn() -> bool,
) -> Result<(Vec<Asset>, usize)> {
    let links = request.media.map(|_| pairing::pair(entries));
    let no_pair = pairing::Pairing::default();
    let mut assets = Vec::new();
    let mut other_files = 0;
    let next_year = next_year();
    let mut nested_guard = None;
    for (index, (path, metadata)) in entries.iter().enumerate() {
        check_preview_cancelled(cancel)?;
        let link = links.as_ref().map_or(&no_pair, |links| &links[index]);
        if link.parent.is_some() {
            continue;
        }
        let ext = extension(path);
        let paths = || std::iter::once(index).chain(link.companions.iter().copied());
        let skip_group = |skipped: &mut Vec<SkippedFile>, reason: &str| {
            skipped.extend(paths().map(|index| skipped_path(&entries[index].0, reason)));
        };
        if !metadata.is_dir() && request.media.is_some_and(|kind| !kind.includes(&ext)) {
            other_files += 1;
            for &index in &link.companions {
                let companion = &entries[index].0;
                if request.media == Some(MediaKind::Videos) && extension(companion) == "mov" {
                    skipped.push(skipped_path(
                        companion,
                        "Part of a Live Photo. Sorted with Photos.",
                    ));
                } else {
                    other_files += 1;
                }
            }
            continue;
        }
        if let Some(reason) = skip_reason(metadata, &ext) {
            skip_group(skipped, reason);
            continue;
        }
        if link.ambiguous {
            skip_group(skipped, "More than one file could own a companion");
            continue;
        }
        if !matches_rule(request, &ext) {
            skip_group(skipped, "Does not match the rule");
            continue;
        }
        // The caller holds the source root. A nested directory only needs
        // to be locked again when inspection moves to another parent.
        let parent = path
            .parent()
            .ok_or_else(|| CoreError::invalid("Missing source folder."))?;
        if parent != source {
            if !nested_guard
                .as_ref()
                .is_some_and(|(held, _)| *held == parent)
            {
                nested_guard = Some((parent, DirectoryGuard::parents(path)));
            }
            if let Some((_, Err(reason))) = &nested_guard {
                skip_group(skipped, reason);
                continue;
            }
        }
        let mut files = Vec::with_capacity(1 + link.companions.len());
        let mut capture = None;
        for member in paths() {
            let (member_path, member_metadata) = &entries[member];
            let capture_extension =
                (index == member && request.media.is_some()).then_some(ext.as_str());
            match SortFile::inspect(member_path, member_metadata, capture_extension) {
                Ok((file, read_date)) => {
                    files.push(file);
                    capture = capture.or(read_date);
                }
                Err(reason) => {
                    let reason = if link.companions.is_empty() {
                        reason
                    } else {
                        format!(
                            "Couldn't inspect {}. {reason}",
                            member_path
                                .file_name()
                                .unwrap_or_default()
                                .to_string_lossy()
                        )
                    };
                    skip_group(skipped, &reason);
                    break;
                }
            }
        }
        if files.len() != 1 + link.companions.len() {
            continue;
        }
        let date_source = if capture.is_some() {
            DateSource::Metadata
        } else if request.media.is_some() {
            capture = filename_time(filename_stem(path), next_year);
            if capture.is_some() {
                DateSource::Name
            } else {
                DateSource::Modified
            }
        } else {
            DateSource::Modified
        };
        assets.push(Asset {
            files,
            capture,
            date_source,
        });
    }
    Ok((assets, other_files))
}

fn name_available(path: &Path) -> std::result::Result<bool, String> {
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(false),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(true),
        Err(error) => Err(describe_file_error(error.raw_os_error().unwrap_or(5) as u32)),
    }
}

struct DestinationNames {
    exists: bool,
    claimed: HashSet<String>,
    next_suffix: HashMap<(String, Vec<String>), usize>,
}

impl DestinationNames {
    fn inspect(folder: &Path, protected: &[PathBuf]) -> std::result::Result<Self, String> {
        if is_protected(folder, protected) {
            return Err("Destination is in a protected folder".into());
        }
        let _guard = DirectoryGuard::parents(&folder.join("probe"))?;
        let exists = !name_available(folder)?;
        Ok(Self {
            exists,
            claimed: HashSet::new(),
            next_suffix: HashMap::new(),
        })
    }

    /// Reserve all names together. An occupied sidecar bumps the whole group.
    /// Preview remembers each folder's initial state. Apply always rechecks it.
    fn reserve(
        &mut self,
        folder: &Path,
        asset: &Asset,
        stem: &str,
        skip_collisions: bool,
        cancel: &dyn Fn() -> bool,
    ) -> std::result::Result<Option<(Vec<PathBuf>, bool)>, String> {
        let primary = asset.primary();
        let suffixes: Vec<_> = asset
            .files
            .iter()
            .map(|file| pairing::suffix(&file.path, &primary.path))
            .collect();
        let preserve_names = filename_stem(&primary.path) == stem;
        let mut index = 1;
        let mut key = None;
        while index <= MAX_FILES + 1 {
            if cancel() {
                return Err("Preview cancelled.".into());
            }
            let filenames: Vec<_> = if index == 1 && preserve_names {
                asset.files.iter().map(|file| file.name.clone()).collect()
            } else {
                let stem = if index == 1 {
                    stem.to_owned()
                } else {
                    format!("{stem} ({index})")
                };
                suffixes
                    .iter()
                    .map(|suffix| format!("{stem}{suffix}"))
                    .collect()
            };
            let candidates: Vec<_> = filenames.iter().map(|name| folder.join(name)).collect();
            if preserve_names
                && index == 1
                && primary
                    .path
                    .parent()
                    .is_some_and(|parent| same_path(parent, folder))
            {
                return Ok(None);
            }
            let mut names = HashSet::with_capacity(filenames.len());
            let mut collision = false;
            for (filename, candidate) in filenames.iter().zip(&candidates) {
                let lower = filename.to_lowercase();
                let occupied =
                    self.claimed.contains(&lower) || (self.exists && !name_available(candidate)?);
                if !names.insert(lower) {
                    return Err("Companions would have the same destination name.".into());
                }
                if occupied {
                    if skip_collisions {
                        return Err("Destination name is already in use.".into());
                    }
                    collision = true;
                }
            }
            if !collision {
                self.claimed.extend(names);
                if let Some(key) = key {
                    self.next_suffix.insert(key, index + 1);
                }
                return Ok(Some((candidates, index > 1)));
            }
            if index == 1 {
                let mut suffix_set: Vec<_> = suffixes
                    .iter()
                    .map(|suffix| suffix.to_lowercase())
                    .collect();
                suffix_set.sort_unstable();
                let signature = (stem.to_lowercase(), suffix_set);
                index = self.next_suffix.get(&signature).copied().unwrap_or(2);
                key = Some(signature);
            } else {
                index += 1;
            }
        }
        Err("Couldn't find a free destination name.".into())
    }
}

struct FolderScan<'a> {
    destination: &'a Path,
    recurse: bool,
    protected: &'a [PathBuf],
    cancel: &'a dyn Fn() -> bool,
    media: Option<MediaKind>,
    count: usize,
    visited: usize,
    other_files: usize,
    entries: Vec<(PathBuf, Metadata)>,
    skipped: Vec<SkippedFile>,
}

/// Whether a media sort needs to look at a file: a photo or video, or a
/// sidecar that can belong to one. Everything else is left alone.
fn media_candidate(extension: &str) -> bool {
    MediaKind::PhotosAndVideos.includes(extension)
        || matches!(extension, "xmp" | "aae" | "thm" | "lrv")
}

impl FolderScan<'_> {
    fn read(&mut self, folder: &Path, depth: usize) -> Result<()> {
        check_preview_cancelled(self.cancel)?;
        let entries = match fs::read_dir(folder) {
            Ok(entries) => entries,
            Err(error) if depth > 0 => {
                self.skipped.push(skipped_path(
                    folder,
                    describe_file_error(error.raw_os_error().unwrap_or(5) as u32),
                ));
                return Ok(());
            }
            Err(error) => {
                return Err(CoreError::win32(
                    "Reading a folder",
                    error.raw_os_error().unwrap_or(5) as u32,
                ));
            }
        };
        for entry in entries {
            check_preview_cancelled(self.cancel)?;
            self.visited += 1;
            if self.media.is_some() && self.visited > MAX_MEDIA_WALK {
                return Err(CoreError::rejected(
                    "This folder holds more than a million files and folders. Choose a smaller folder or turn off Include subfolders.",
                ));
            }
            let entry = entry.map_err(|error| {
                CoreError::win32(
                    "Reading a folder entry",
                    error.raw_os_error().unwrap_or(5) as u32,
                )
            })?;
            let path = entry.path();
            // A media sort counts other files without keeping them, so they
            // never use up the entry limit. Folders are still walked below.
            if self.media.is_some()
                && entry.file_type().is_ok_and(|kind| !kind.is_dir())
                && !media_candidate(&extension(&path))
            {
                self.other_files += 1;
                continue;
            }
            self.count += 1;
            if self.count > MAX_FILES {
                return Err(CoreError::rejected(if self.media.is_some() {
                    "The scan has more than 20,000 photos and videos. Choose a smaller folder or turn off Include subfolders."
                } else {
                    "The scan has more than 20,000 entries. Choose a smaller folder or turn off Include subfolders."
                }));
            }
            let metadata = match entry.metadata() {
                Ok(metadata) => metadata,
                Err(error) => {
                    self.skipped.push(skipped_path(
                        &path,
                        describe_file_error(error.raw_os_error().unwrap_or(5) as u32),
                    ));
                    continue;
                }
            };
            if !metadata.is_dir() || metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
            {
                self.entries.push((path, metadata));
                continue;
            }
            if !self.recurse
                || same_path(&path, self.destination)
                || (same_path(folder, self.destination) && is_media_output_folder(&path))
            {
                continue;
            }
            let reason = if depth >= MAX_MEDIA_DEPTH {
                Some("Subfolder is beyond the eight-level scan limit")
            } else if is_protected(&path, self.protected) {
                Some("Protected folder")
            } else {
                skip_reason(&metadata, "")
            };
            if let Some(reason) = reason {
                self.skipped.push(skipped_path(&path, reason));
                continue;
            }
            match DirectoryGuard::parents(&path.join("probe")) {
                Ok(_guard) => self.read(&path, depth + 1)?,
                Err(reason) => self.skipped.push(skipped_path(&path, reason)),
            }
        }
        Ok(())
    }
}

fn is_media_output_folder(path: &Path) -> bool {
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    (name.len() == 4
        && name
            .parse::<i64>()
            .is_ok_and(|year| (1900..=2200).contains(&year)))
        || ["Screenshots", "Duplicates"]
            .iter()
            .any(|folder| name.eq_ignore_ascii_case(folder))
        || MONTHS
            .iter()
            .enumerate()
            .any(|(index, month)| name.eq_ignore_ascii_case(&format!("{:02} - {month}", index + 1)))
}

fn skipped_path(path: &Path, reason: impl Into<String>) -> SkippedFile {
    SkippedFile {
        file_name: path
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned(),
        path: path.to_string_lossy().into_owned(),
        reason: reason.into(),
    }
}

fn check_preview_cancelled(cancel: &dyn Fn() -> bool) -> Result<()> {
    if cancel() {
        Err(CoreError::new(ErrorCode::Cancelled, "Preview cancelled."))
    } else {
        Ok(())
    }
}

/// The relative path of a nested file's containing folder, excluding the source root.
fn relative_source_folder(path: &Path, source: &Path) -> Option<String> {
    let parent = path.parent()?.strip_prefix(source).ok()?;
    (!parent.as_os_str().is_empty()).then(|| parent.to_string_lossy().into_owned())
}

pub fn plan(request: &PlanRequest) -> Result<Plan> {
    plan_with_cancel(request, &|| false)
}

pub fn plan_with_cancel(request: &PlanRequest, cancel: &dyn Fn() -> bool) -> Result<Plan> {
    plan_with_progress(request, cancel, &|_| {})
}

pub fn plan_with_progress(
    request: &PlanRequest,
    cancel: &dyn Fn() -> bool,
    progress: &dyn Fn(PlanProgress),
) -> Result<Plan> {
    if request.media.is_some() && request.group_by != GroupBy::Date {
        return Err(CoreError::invalid(
            "Photo and video sorting groups files by date.",
        ));
    }
    if request.media.is_none()
        && (request.include_subfolders
            || request.screenshots_folder
            || request.rename_by_date
            || request.find_duplicates)
    {
        return Err(CoreError::invalid(
            "These options are available in Photos and Videos.",
        ));
    }
    let protected = protected_sort_roots();
    let source = validate_root(&request.source, &protected)?;
    let root = match request.destination.as_deref().map(str::trim) {
        Some(destination) if !destination.is_empty() => validate_root(destination, &protected)?,
        _ => source.clone(),
    };
    let _source_guard =
        DirectoryGuard::parents(&source.join("probe")).map_err(CoreError::rejected)?;
    let mut scan = FolderScan {
        destination: &root,
        recurse: request.include_subfolders,
        protected: &protected,
        cancel,
        media: request.media,
        count: 0,
        visited: 0,
        other_files: 0,
        entries: Vec::new(),
        skipped: Vec::new(),
    };
    scan.read(&source, 0)?;
    let mut skipped = scan.skipped;
    let mut entries = scan.entries;
    entries.sort_by_cached_key(|(path, _)| path.to_string_lossy().to_lowercase());

    let (assets, inspected_other_files) =
        inspect_assets(request, &source, &entries, &mut skipped, cancel)?;
    let other_files = scan.other_files + inspected_other_files;
    let matches = if request.find_duplicates {
        duplicates::classify(&assets, &mut skipped, cancel, progress)?
    } else {
        duplicates::Matches {
            keeper: vec![None; assets.len()],
            unavailable: vec![false; assets.len()],
        }
    };
    // Plan keepers first so a duplicate can reference a stable preview ID.
    let (keepers, copies): (Vec<_>, Vec<_>) = (0..assets.len())
        .filter(|&index| !matches.unavailable[index])
        .partition(|&index| matches.keeper[index].is_none());
    let mut primary_ids = vec![None; assets.len()];
    let mut destination_names = HashMap::new();
    let mut folders = HashSet::new();
    let mut operations = Vec::new();
    let mut total_bytes = 0u64;
    let mut duplicate_count = 0;
    let mut duplicate_bytes = 0u64;
    for index in keepers.into_iter().chain(copies) {
        check_preview_cancelled(cancel)?;
        let asset = &assets[index];
        let duplicate_of = matches.keeper[index].and_then(|keeper| primary_ids[keeper]);
        let primary = asset.primary();
        let capture = asset.capture;
        let changed = local_date(primary.identity.modified_ticks);
        let date = capture.map_or(changed, |taken| {
            (taken.date.year, taken.date.month, taken.date.day)
        });
        let mut folder = relative_folder(request, &extension(&primary.path), date);
        if duplicate_of.is_some() {
            folder = "Duplicates".into();
        } else if request.screenshots_folder && is_screenshot(&primary.name) {
            folder = format!(r"Screenshots\{folder}");
        }
        let stem = if request.rename_by_date && duplicate_of.is_none() {
            capture
                .and_then(|taken| {
                    taken.time.map(|(hour, minute, second)| {
                        format!("{} {hour:02}.{minute:02}.{second:02}", taken.date.iso())
                    })
                })
                .unwrap_or_else(|| filename_stem(&primary.path).to_owned())
        } else {
            filename_stem(&primary.path).to_owned()
        };
        let destination_dir = root.join(&folder);
        let names = destination_names
            .entry(destination_dir.clone())
            .or_insert_with(|| DestinationNames::inspect(&destination_dir, &protected));
        let reserve = match names {
            Ok(names) => names.reserve(
                &destination_dir,
                asset,
                &stem,
                request.skip_collisions,
                cancel,
            ),
            Err(reason) => Err(reason.clone()),
        };
        let (destinations, renamed) = match reserve {
            Ok(Some(reserved)) => reserved,
            Ok(None) => continue,
            Err(reason) => {
                check_preview_cancelled(cancel)?;
                skipped.extend(
                    asset
                        .files
                        .iter()
                        .map(|file| skipped_path(&file.path, &reason)),
                );
                continue;
            }
        };
        folders.insert(folder.to_lowercase());
        let primary_id = operations.len() as u32 + 1;
        primary_ids[index] = Some(primary_id);
        if duplicate_of.is_some() {
            duplicate_count += 1;
        }
        let companion_ids: Vec<_> =
            (primary_id + 1..primary_id + asset.files.len() as u32).collect();
        for (offset, (file, destination)) in asset.files.iter().zip(destinations).enumerate() {
            let changed = local_date(file.identity.modified_ticks);
            total_bytes = total_bytes.saturating_add(file.identity.size_bytes);
            if duplicate_of.is_some() {
                duplicate_bytes = duplicate_bytes.saturating_add(file.identity.size_bytes);
            }
            operations.push(PlannedOperation {
                id: primary_id + offset as u32,
                source: file.path.to_string_lossy().into_owned(),
                destination: destination.to_string_lossy().into_owned(),
                file_name: file.name.clone(),
                destination_folder: folder.clone(),
                size_bytes: file.identity.size_bytes,
                modified: if file.identity.modified_ticks > 0 {
                    format!("{:04}-{:02}-{:02}", changed.0, changed.1, changed.2)
                } else {
                    "Not reported".into()
                },
                renamed,
                identity: Some(file.identity),
                captured: capture.map(|taken| taken.date.iso()),
                date_source: request.media.map(|_| asset.date_source),
                taken_at: capture.and_then(CaptureTime::iso),
                relative_folder: relative_source_folder(&file.path, &source),
                companion_of: (offset > 0).then_some(primary_id),
                duplicate_of,
                kind: request.media.map(|_| {
                    if duplicate_of.is_some() {
                        OperationKind::Duplicate
                    } else {
                        OperationKind::Move
                    }
                }),
                companion_ids: if offset == 0 {
                    companion_ids.clone()
                } else {
                    Vec::new()
                },
            });
        }
    }
    let renamed_count = operations.iter().filter(|o| o.renamed).count();
    // Leave room for the request envelope and the managed JSON encoder's
    // Unicode/HTML escaping. Ordinary ASCII paths retain the 20,000-file limit.
    let mut request_bytes = 128 * 1024;
    for operation in &operations {
        let apply = ApplyOperation::from(operation);
        request_bytes += serde_json::to_vec(&apply)
            .map_err(|e| CoreError::invalid(e.to_string()))?
            .len();
        request_bytes += [&apply.source, &apply.destination]
            .iter()
            .flat_map(|text| text.bytes())
            .filter(|byte| !byte.is_ascii_alphanumeric() && !b"_-. :/\\".contains(byte))
            .count()
            * 5;
    }
    if request_bytes > 16 * 1024 * 1024 {
        return Err(CoreError::rejected(
            "The preview is too large to apply safely. Choose a smaller folder or filter by file type.",
        ));
    }
    Ok(Plan {
        source: source.to_string_lossy().into_owned(),
        destination: root.to_string_lossy().into_owned(),
        operations,
        skipped,
        total_bytes,
        folder_count: folders.len(),
        renamed_count,
        other_files,
        duplicate_count,
        duplicate_bytes,
        include_subfolders: request.include_subfolders,
    })
}

/// Creates the missing folders between `root` and `folder`, recording each
/// one so undo can remove it again if it ends up empty.
fn create_folders(folder: &Path, root: &Path, journal: &Journal, batch_id: &str) -> Result<()> {
    let mut missing = Vec::new();
    let mut current = folder.to_path_buf();
    while !current.exists() {
        if !is_within(&current, root) || same_path(&current, root) {
            return Err(CoreError::rejected(
                "Destination is outside the chosen folder.",
            ));
        }
        missing.push(current.clone());
        if !current.pop() {
            break;
        }
    }
    for directory in missing.into_iter().rev() {
        // A newly created ancestor must pass the same no-link checks before
        // creating its children. An existing ancestor is held against rename.
        let _guard = DirectoryGuard::parents(&directory).map_err(CoreError::rejected)?;
        fs::create_dir(&directory).map_err(|e| {
            CoreError::win32("Creating a folder", e.raw_os_error().unwrap_or(0) as u32)
        })?;
        journal.append(&Event::DirectoryCreated {
            batch_id: batch_id.to_owned(),
            path: directory.to_string_lossy().into_owned(),
        })?;
    }
    Ok(())
}

pub fn apply(request: &ApplyRequest) -> Result<ApplyResult> {
    apply_with_cancel(request, &|| false)
}

pub fn apply_with_cancel(request: &ApplyRequest, cancel: &dyn Fn() -> bool) -> Result<ApplyResult> {
    let _operation = FILE_OPERATIONS
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let protected = protected_sort_roots();
    let source = validate_root(&request.source, &protected)?;
    let root = validate_root(&request.destination, &protected)?;
    let journal = Journal::open(&request.journal_directory)?;
    let _source_guard =
        DirectoryGuard::parents(&source.join("probe")).map_err(CoreError::rejected)?;
    let _root_guard = DirectoryGuard::parents(&root.join("probe")).map_err(CoreError::rejected)?;

    // Validate everything before recording or moving anything.
    let mut planned = Vec::with_capacity(request.operations.len());
    let mut ids = HashMap::new();
    let mut sources = HashSet::new();
    let mut destinations = HashSet::new();
    for (index, op) in request.operations.iter().enumerate() {
        if ids.insert(op.id, index).is_some()
            || !sources.insert(op.source.to_lowercase())
            || !destinations.insert(op.destination.to_lowercase())
        {
            return Err(CoreError::rejected(
                "Duplicate file operations were rejected.",
            ));
        }
        let from = PathBuf::from(&op.source);
        let to = PathBuf::from(&op.destination);
        let source_matches = from.parent().is_some_and(|parent| {
            same_path(parent, &source)
                || (request.include_subfolders
                    && is_within(parent, &source)
                    && parent
                        .components()
                        .count()
                        .saturating_sub(source.components().count())
                        <= MAX_MEDIA_DEPTH)
        });
        if !is_plain_absolute(&from)
            || !is_plain_absolute(&to)
            || !source_matches
            || is_protected(&from, &protected)
            || is_protected(&to, &protected)
            || same_path(&from, &to)
            || !is_within(&to, &root)
            || same_path(&to, &root)
        {
            return Err(CoreError::rejected(format!(
                "The move for {:?} doesn't match the previewed folder; nothing was changed.",
                from.file_name().unwrap_or_default()
            )));
        }
        planned.push(PlannedMove {
            op_id: op.id,
            companion_of: op.companion_of,
            source: op.source.clone(),
            destination: op.destination.clone(),
        });
    }

    let groups = approved_groups(&request.operations, &ids)?;
    let batch_id = new_batch_id();
    journal.append(&Event::BatchStarted {
        batch_id: batch_id.clone(),
        kind: BatchKind::Organize,
        title: request.title.clone(),
        at_unix_ms: cleanup_core::time::unix_millis_now(),
        operations: planned.clone(),
    })?;

    let mut moved = 0;
    let mut failures = Vec::new();
    for group in groups {
        if cancel() {
            break;
        }
        let approved: Vec<_> = group
            .iter()
            .map(|&index| &request.operations[index])
            .collect();
        moved += apply_group(
            &approved,
            &source,
            &root,
            &journal,
            &batch_id,
            &mut failures,
        )?;
    }
    journal.append(&Event::BatchFinished {
        batch_id: batch_id.clone(),
        at_unix_ms: cleanup_core::time::unix_millis_now(),
    })?;
    Ok(ApplyResult {
        batch_id,
        moved,
        failed: failures.len(),
        failures,
    })
}

fn approved_groups(
    operations: &[ApplyOperation],
    ids: &HashMap<u32, usize>,
) -> Result<Vec<Vec<usize>>> {
    let invalid = || {
        CoreError::rejected(
            "Select each photo or video with all of its companions. Nothing was moved.",
        )
    };
    let mut groups = Vec::new();
    let mut seen = HashSet::new();
    for (index, primary) in operations
        .iter()
        .enumerate()
        .filter(|(_, op)| op.companion_of.is_none())
    {
        let mut group = vec![index];
        seen.insert(primary.id);
        for id in &primary.companion_ids {
            let member = ids.get(id).copied().ok_or_else(invalid)?;
            let companion = &operations[member];
            let same_parent = |a: &str, b: &str| Path::new(a).parent() == Path::new(b).parent();
            if companion.companion_of != Some(primary.id)
                || !companion.companion_ids.is_empty()
                || !same_parent(&companion.source, &primary.source)
                || !same_parent(&companion.destination, &primary.destination)
                || !seen.insert(*id)
            {
                return Err(invalid());
            }
            group.push(member);
        }
        groups.push(group);
    }
    if seen.len() != operations.len() {
        return Err(invalid());
    }
    Ok(groups)
}

fn check_file(
    path: &Path,
    expected: Option<FileIdentity>,
) -> std::result::Result<LockedFile, String> {
    let file = LockedFile::open(path).map_err(|error| error.message)?;
    if expected.is_none() || file.identity().ok() != expected {
        return Err("The file changed since it was reviewed.".into());
    }
    let metadata = file.metadata().map_err(|_| describe_file_error(2))?;
    if !metadata.is_file() {
        return Err("This entry is no longer a regular file.".into());
    }
    if let Some(reason) = skip_reason(&metadata, &extension(path)) {
        return Err(reason.into());
    }
    Ok(file)
}

fn require_free(path: &Path) -> std::result::Result<(), String> {
    if name_available(path)? {
        Ok(())
    } else {
        Err(format!(
            "{} is already in use.",
            path.file_name().unwrap_or_default().to_string_lossy()
        ))
    }
}

fn apply_group(
    approved: &[&ApplyOperation],
    source: &Path,
    root: &Path,
    journal: &Journal,
    batch_id: &str,
    failures: &mut Vec<Failure>,
) -> Result<usize> {
    let first = approved[0];
    let mut completed = Vec::new();
    let result = (|| -> std::result::Result<(), String> {
        let original = Path::new(&first.source);
        let wanted = Path::new(&first.destination);
        let _source_guard = DirectoryGuard::parents(original)?;
        let _destination_guard = DirectoryGuard::parents(wanted)?;
        for parent in original
            .ancestors()
            .skip(1)
            .take_while(|path| !same_path(path, source))
        {
            let metadata =
                fs::symlink_metadata(parent).map_err(|_| "A source folder cannot be inspected.")?;
            if let Some(reason) = skip_reason(&metadata, "") {
                return Err(reason.into());
            }
        }
        // Acquire every source before moving any. A changed or locked
        // companion or a new collision leaves the whole group in place.
        let mut files = Vec::with_capacity(approved.len());
        for op in approved {
            files.push(
                check_file(Path::new(&op.source), op.identity).map_err(|error| {
                    format!(
                        "{}: {error}",
                        Path::new(&op.source)
                            .file_name()
                            .unwrap_or_default()
                            .to_string_lossy()
                    )
                })?,
            );
            require_free(Path::new(&op.destination))?;
        }
        let folder = wanted.parent().ok_or("Invalid destination.")?;
        create_folders(folder, root, journal, batch_id).map_err(|error| error.message)?;
        let _created_guard = DirectoryGuard::parents(wanted)?;
        for (file, op) in files.into_iter().zip(approved) {
            let identity = file
                .move_to(Path::new(&op.destination), |identity| {
                    journal.append(&Event::MovePrepared {
                        batch_id: batch_id.to_owned(),
                        op_id: op.id,
                        identity,
                    })
                })
                .map_err(|error| error.message)?;
            // Record the committed move before continuing, so a crash can
            // still recover every member that reached its destination.
            completed.push((*op, identity));
            record_move(journal, batch_id, op, Some(identity), None)
                .map_err(|error| error.message)?;
        }
        Ok(())
    })();
    let Err(reason) = result else {
        return Ok(completed.len());
    };
    let mut remaining = 0;
    for (op, identity) in completed.iter().rev() {
        let rolled_back = restore_file(
            Path::new(&op.source),
            Path::new(&op.destination),
            Some(*identity),
            journal,
            batch_id,
            op.id,
        );
        if let Err(error) = rolled_back {
            remaining += 1;
            failures.push(Failure {
                file_name: file_name(&op.source),
                reason: format!("Couldn't put back this companion after a group failure. {error}"),
            });
        }
    }
    for op in &approved[completed.len()..] {
        record_move(journal, batch_id, op, None, Some(reason.clone()))?;
    }
    if remaining == 0 {
        failures.extend(approved.iter().map(|op| Failure {
            file_name: file_name(&op.source),
            reason: reason.clone(),
        }));
    } else {
        failures.extend(approved[completed.len()..].iter().map(|op| Failure {
            file_name: file_name(&op.source),
            reason: reason.clone(),
        }));
    }
    Ok(remaining)
}

fn file_name(path: &str) -> String {
    Path::new(path)
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .into_owned()
}

fn record_move(
    journal: &Journal,
    batch_id: &str,
    op: &ApplyOperation,
    identity: Option<FileIdentity>,
    detail: Option<String>,
) -> Result<()> {
    journal.append(&Event::MoveCompleted {
        batch_id: batch_id.to_owned(),
        op_id: op.id,
        outcome: if identity.is_some() {
            MoveOutcome::Moved
        } else {
            MoveOutcome::Failed
        },
        destination: op.destination.clone(),
        detail,
        identity,
    })
}

fn restore_file(
    original: &Path,
    current: &Path,
    identity: Option<FileIdentity>,
    journal: &Journal,
    batch_id: &str,
    op_id: u32,
) -> std::result::Result<(), String> {
    let _original_guard = DirectoryGuard::parents(original)?;
    let _current_guard = DirectoryGuard::parents(current)?;
    let file = preflight_restore(original, current, identity)?;
    restore_locked(file, original, journal, batch_id, op_id)
}

fn preflight_restore(
    original: &Path,
    current: &Path,
    identity: Option<FileIdentity>,
) -> std::result::Result<LockedFile, String> {
    if !is_plain_absolute(original) || !is_plain_absolute(current) {
        return Err("The history entry is not valid.".into());
    }
    let file = check_file(current, identity)?;
    require_free(original)?;
    if !original.parent().is_some_and(Path::is_dir) {
        return Err("The original folder no longer exists.".into());
    }
    Ok(file)
}

fn restore_locked(
    file: LockedFile,
    original: &Path,
    journal: &Journal,
    batch_id: &str,
    op_id: u32,
) -> std::result::Result<(), String> {
    file.move_to(original, |identity| {
        journal.append(&Event::UndoPrepared {
            batch_id: batch_id.to_owned(),
            op_id,
            identity,
        })
    })
    .map_err(|error| error.message)?;
    journal
        .append(&Event::MoveUndone {
            batch_id: batch_id.to_owned(),
            op_id,
            outcome: UndoOutcome::Restored,
            detail: None,
        })
        .map_err(|error| error.message)
}

pub fn undo(request: &UndoRequest) -> Result<UndoResult> {
    let _operation = FILE_OPERATIONS
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let journal = Journal::open(&request.journal_directory)?;
    let events = journal.read_batch(&request.batch_id)?;
    let batch = organize_batch(&events, &request.batch_id).ok_or_else(|| {
        CoreError::new(
            ErrorCode::NotFound,
            "There is nothing to undo for this entry.",
        )
    })?;

    let mut restored = 0;
    let mut conflicts = Vec::new();
    let mut by_primary = HashMap::<u32, Vec<_>>::new();
    let mut order = Vec::new();
    for state in batch.moves.iter().rev().filter(|m| m.moved && !m.undone) {
        let id = state.companion_of.unwrap_or(state.op_id);
        by_primary
            .entry(id)
            .or_insert_with(|| {
                order.push(id);
                Vec::new()
            })
            .push(state);
    }
    let journal_id = &request.batch_id;
    for id in order {
        let group = &by_primary[&id];
        let mut guards = Vec::new();
        let prepared: std::result::Result<Vec<_>, String> = group
            .iter()
            .map(|state| {
                let original = Path::new(&state.source);
                let current = Path::new(&state.destination);
                guards.push(DirectoryGuard::parents(original)?);
                guards.push(DirectoryGuard::parents(current)?);
                preflight_restore(original, current, state.identity)
            })
            .collect();
        let outcomes = match prepared {
            Ok(files) => files
                .into_iter()
                .zip(group)
                .map(|(file, state)| {
                    restore_locked(
                        file,
                        Path::new(&state.source),
                        &journal,
                        journal_id,
                        state.op_id,
                    )
                })
                .collect(),
            Err(error) => vec![Err(error); group.len()],
        };
        for (state, outcome) in group.iter().zip(outcomes) {
            match outcome {
                Ok(()) => restored += 1,
                Err(reason) => {
                    journal.append(&Event::MoveUndone {
                        batch_id: journal_id.clone(),
                        op_id: state.op_id,
                        outcome: UndoOutcome::Conflict,
                        detail: Some(reason.clone()),
                    })?;
                    conflicts.push(Failure {
                        file_name: file_name(&state.source),
                        reason,
                    });
                }
            }
        }
    }
    // Remove folders this batch created, deepest first, only if now empty.
    for directory in batch.created_directories.iter().rev().map(Path::new) {
        if is_plain_absolute(directory) {
            if let Ok(_guard) = DirectoryGuard::parents(directory) {
                if fs::symlink_metadata(directory).is_ok_and(|metadata| {
                    metadata.is_dir()
                        && metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0
                }) {
                    let _ = fs::remove_dir(directory);
                }
            }
        }
    }
    Ok(UndoResult {
        restored,
        conflicts,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Fixture {
        root: PathBuf,
        inbox: PathBuf,
        journal: PathBuf,
    }

    impl Fixture {
        fn new(name: &str) -> Self {
            // The system temp folder lives under LocalAppData, which the
            // organizer refuses, so tests work in a folder beside the target dir.
            let root = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                .join("..\\..\\target\\organizer-tests")
                .join(format!("{name}-{}", new_batch_id()));
            let root = std::path::absolute(&root).unwrap();
            let root = PathBuf::from(root.to_string_lossy().replace(r"\\?\", ""));
            let root: PathBuf = root.components().collect();
            let inbox = root.join("inbox");
            fs::create_dir_all(&inbox).unwrap();
            Self {
                journal: root.join("journal"),
                inbox,
                root,
            }
        }

        fn file(&self, name: &str, content: &str) -> PathBuf {
            let path = self.inbox.join(name);
            fs::write(&path, content).unwrap();
            path
        }

        fn plan(&self, group_by: GroupBy, date_folders: DateFolders) -> Plan {
            self.request(group_by, date_folders, None).unwrap()
        }

        fn request(
            &self,
            group_by: GroupBy,
            date_folders: DateFolders,
            media: Option<MediaKind>,
        ) -> Result<Plan> {
            plan(&PlanRequest {
                source: self.inbox.to_string_lossy().into_owned(),
                group_by,
                date_folders,
                destination: None,
                match_extension: None,
                match_category: None,
                skip_collisions: false,
                media,
                include_subfolders: false,
                screenshots_folder: false,
                rename_by_date: false,
                find_duplicates: false,
            })
        }

        fn bytes(&self, name: &str, content: &[u8]) -> PathBuf {
            let path = self.inbox.join(name);
            fs::write(&path, content).unwrap();
            path
        }

        fn apply(&self, plan: &Plan) -> ApplyResult {
            apply(&self.approved(plan)).unwrap()
        }

        fn approved(&self, plan: &Plan) -> ApplyRequest {
            ApplyRequest {
                source: plan.source.clone(),
                destination: plan.destination.clone(),
                title: "test".into(),
                include_subfolders: plan.include_subfolders,
                journal_directory: self.journal.to_string_lossy().into_owned(),
                operations: plan.operations.iter().map(ApplyOperation::from).collect(),
            }
        }

        fn media(&self, media: MediaKind) -> PlanRequest {
            serde_json::from_value(serde_json::json!({
                "source": self.inbox,
                "groupBy": "date",
                "dateFolders": "yearMonth",
                "media": media,
            }))
            .unwrap()
        }
    }

    impl Drop for Fixture {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.root);
        }
    }

    #[test]
    fn interrupted_move_and_undo_are_reconciled_by_prepared_identity() {
        let f = Fixture::new("recovery");
        f.file("a.png", "original");
        let plan = f.plan(GroupBy::Type, DateFolders::None);
        let operation = &plan.operations[0];
        fs::create_dir_all(Path::new(&operation.destination).parent().unwrap()).unwrap();
        let journal = Journal::open(f.journal.to_str().unwrap()).unwrap();
        let id = new_batch_id();
        journal
            .append(&Event::BatchStarted {
                batch_id: id.clone(),
                kind: BatchKind::Organize,
                title: "interrupted fixture".into(),
                at_unix_ms: 1,
                operations: vec![PlannedMove {
                    op_id: operation.id,
                    companion_of: None,
                    source: operation.source.clone(),
                    destination: operation.destination.clone(),
                }],
            })
            .unwrap();
        LockedFile::open(Path::new(&operation.source))
            .unwrap()
            .move_to(Path::new(&operation.destination), |identity| {
                journal.append(&Event::MovePrepared {
                    batch_id: id.clone(),
                    op_id: operation.id,
                    identity,
                })
            })
            .unwrap();
        let batch = organize_batch(&journal.read_batch(&id).unwrap(), &id).unwrap();
        assert!(batch.moves[0].moved);
        LockedFile::open(Path::new(&operation.destination))
            .unwrap()
            .move_to(Path::new(&operation.source), |identity| {
                journal.append(&Event::UndoPrepared {
                    batch_id: id.clone(),
                    op_id: operation.id,
                    identity,
                })
            })
            .unwrap();
        let batch = organize_batch(&journal.read_batch(&id).unwrap(), &id).unwrap();
        // Recovery must remember the completed forward move even after a crash
        // during undo, when the destination has already disappeared.
        assert!(batch.moves[0].undone);
        assert_eq!(fs::read_to_string(&operation.source).unwrap(), "original");
    }

    #[test]
    fn simple_mode_sorts_into_doc_media_binary_and_others() {
        let f = Fixture::new("simple");
        f.file("a.pdf", "1");
        f.file("b.mp3", "2");
        f.file("c.dll", "3");
        f.file("d.zip", "4");
        f.file("e.blend", "5");
        let plan = f.plan(GroupBy::Simple, DateFolders::None);
        let folders: Vec<&str> = plan
            .operations
            .iter()
            .map(|o| o.destination_folder.as_str())
            .collect();
        assert_eq!(folders, vec!["Doc", "Media", "Binary", "Binary", "Others"]);
        let result = f.apply(&plan);
        assert_eq!(result.moved, 5);
        assert!(f.inbox.join("Binary").join("c.dll").exists());
    }

    #[test]
    fn plans_by_type_without_touching_disk() {
        let f = Fixture::new("plan");
        f.file("photo.png", "p");
        f.file("report.pdf", "d");
        f.file("setup.exe", "e");
        f.file("song.crdownload", "partial");
        f.file("shortcut.lnk", "l");
        fs::create_dir(f.inbox.join("Existing folder")).unwrap();
        let plan = f.plan(GroupBy::Type, DateFolders::None);
        let folders: Vec<&str> = plan
            .operations
            .iter()
            .map(|o| o.destination_folder.as_str())
            .collect();
        assert_eq!(folders, vec!["Images", "Documents", "Installers"]);
        let reasons: Vec<&str> = plan.skipped.iter().map(|s| s.reason.as_str()).collect();
        assert_eq!(reasons, vec!["Shortcut", "Download still in progress"]);
        assert!(
            !f.inbox.join("Images").exists(),
            "planning must not create folders"
        );
    }

    #[test]
    fn collisions_are_renamed_never_overwritten() {
        let f = Fixture::new("collide");
        f.file("a.png", "new");
        fs::create_dir(f.inbox.join("Images")).unwrap();
        fs::write(f.inbox.join("Images").join("a.png"), "existing").unwrap();
        let plan = f.plan(GroupBy::Type, DateFolders::None);
        assert!(plan.operations[0].destination.ends_with("a (2).png"));
        assert!(plan.operations[0].renamed);
        let applied = f.apply(&plan);
        assert_eq!(applied.moved, 1, "{applied:?}");
        assert_eq!(
            fs::read_to_string(f.inbox.join("Images").join("a.png")).unwrap(),
            "existing"
        );
        assert_eq!(
            fs::read_to_string(f.inbox.join("Images").join("a (2).png")).unwrap_or_else(|error| {
                panic!(
                    "Missing approved destination: {error}; planned={:?}; actual={:?}",
                    plan.operations[0].destination,
                    fs::read_dir(f.inbox.join("Images"))
                        .unwrap()
                        .map(|entry| entry.unwrap().file_name())
                        .collect::<Vec<_>>()
                )
            }),
            "new"
        );
    }

    #[test]
    fn case_only_conflicts_within_a_plan_are_resolved() {
        let f = Fixture::new("case-clash");
        let left = f.inbox.join("left");
        let right = f.inbox.join("right");
        fs::create_dir(&left).unwrap();
        fs::create_dir(&right).unwrap();
        let same_date =
            media::tests::jpeg_with(&media::tests::exif(false, 0x9003, "2021:09:15 10:00:00"));
        fs::write(left.join("Report.JPG"), &same_date).unwrap();
        fs::write(right.join("report.jpg"), &same_date).unwrap();
        let mut request = f.media(MediaKind::Photos);
        request.include_subfolders = true;
        let preview = plan(&request).unwrap();
        let [first, second] = preview.operations.as_slice() else {
            unreachable!()
        };
        assert!(first.destination.ends_with("Report.JPG"));
        assert!(second.destination.ends_with("report (2).jpg"));
        assert!(second.renamed);
    }

    #[test]
    fn apply_then_undo_restores_files_and_removes_created_folders() {
        let f = Fixture::new("undo");
        f.file("a.png", "1");
        f.file("b.txt", "2");
        f.file("ünïcødé 日本.zip", "3");
        let plan = f.plan(GroupBy::Type, DateFolders::Year);
        let result = f.apply(&plan);
        assert_eq!((result.moved, result.failed), (3, 0));
        assert!(!f.inbox.join("a.png").exists());

        let undo_result = undo(&UndoRequest {
            journal_directory: f.journal.to_string_lossy().into_owned(),
            batch_id: result.batch_id.clone(),
        })
        .unwrap();
        assert_eq!(undo_result.restored, 3);
        assert!(f.inbox.join("a.png").exists() && f.inbox.join("ünïcødé 日本.zip").exists());
        assert!(
            !f.inbox.join("Images").exists(),
            "created folders are removed when empty"
        );
    }

    #[test]
    fn undo_refuses_changed_files_and_taken_names() {
        let f = Fixture::new("conflict");
        f.file("a.png", "1");
        f.file("b.png", "2");
        let plan = f.plan(GroupBy::Type, DateFolders::None);
        let result = f.apply(&plan);
        // a.png is modified after organizing; a new b.png appears at the original location.
        fs::write(f.inbox.join("Images").join("a.png"), "changed!").unwrap();
        fs::write(f.inbox.join("b.png"), "new file").unwrap();
        let undo_result = undo(&UndoRequest {
            journal_directory: f.journal.to_string_lossy().into_owned(),
            batch_id: result.batch_id,
        })
        .unwrap();
        assert_eq!(undo_result.restored, 0);
        assert_eq!(undo_result.conflicts.len(), 2);
        assert_eq!(
            fs::read_to_string(f.inbox.join("b.png")).unwrap(),
            "new file"
        );
    }

    #[test]
    fn tampered_apply_requests_are_rejected_before_anything_moves() {
        let f = Fixture::new("tamper");
        let file = f.file("a.png", "1");
        let request = ApplyRequest {
            source: f.inbox.to_string_lossy().into_owned(),
            destination: f.inbox.to_string_lossy().into_owned(),
            title: "t".into(),
            include_subfolders: false,
            journal_directory: f.journal.to_string_lossy().into_owned(),
            operations: vec![ApplyOperation {
                id: 1,
                source: file.to_string_lossy().into_owned(),
                destination: f.root.join("outside.png").to_string_lossy().into_owned(),
                identity: FileIdentity::of(&file),
                companion_of: None,
                companion_ids: Vec::new(),
            }],
        };
        assert!(apply(&request).is_err());
        assert!(file.exists());
    }

    #[test]
    fn system_and_app_data_folders_are_refused() {
        for folder in [
            known_folder(KnownFolder::Windows).unwrap(),
            known_folder(KnownFolder::ProgramFiles).unwrap(),
            known_folder(KnownFolder::LocalAppData).unwrap(),
            known_folder(KnownFolder::Profile).unwrap(),
            PathBuf::from(r"C:\"),
        ] {
            assert!(
                validate_folder(&folder.to_string_lossy()).is_err(),
                "{folder:?}"
            );
        }
        assert!(validate_folder("relative").is_err());
    }

    #[test]
    fn date_grouping_builds_year_and_month_folders() {
        assert_eq!(
            date_folder(DateFolders::YearMonth, 2024, 3, 1).as_deref(),
            Some(r"2024\03 - March")
        );
        assert_eq!(
            date_folder(DateFolders::Month, 2024, 12, 1).as_deref(),
            Some("12 - December")
        );
        assert_eq!(
            date_folder(DateFolders::Year, 2024, 1, 1).as_deref(),
            Some("2024")
        );
    }

    #[test]
    fn new_collisions_and_changed_sources_require_a_new_preview() {
        let f = Fixture::new("stale-preview");
        f.file("photo.png", "original");
        let preview = f.plan(GroupBy::Type, DateFolders::None);
        fs::create_dir_all(f.inbox.join("Images")).unwrap();
        fs::write(f.inbox.join("Images\\photo.png"), "new occupant").unwrap();
        let result = f.apply(&preview);
        assert_eq!((result.moved, result.failed), (0, 1));
        assert_eq!(
            fs::read_to_string(f.inbox.join("Images\\photo.png")).unwrap(),
            "new occupant"
        );
        let preview = f.plan(GroupBy::Type, DateFolders::None);
        f.file("photo.png", "changed since preview");
        assert_eq!(f.apply(&preview).moved, 0);
    }

    #[test]
    fn cancelled_apply_leaves_files_untouched() {
        let f = Fixture::new("cancel");
        let file = f.file("photo.png", "image");
        let plan = f.plan(GroupBy::Type, DateFolders::None);
        let request = ApplyRequest {
            source: plan.source,
            destination: plan.destination,
            title: "cancel test".into(),
            include_subfolders: false,
            journal_directory: f.journal.to_string_lossy().into_owned(),
            operations: plan.operations.iter().map(ApplyOperation::from).collect(),
        };
        assert_eq!(apply_with_cancel(&request, &|| true).unwrap().moved, 0);
        assert!(file.exists());
    }

    #[test]
    fn cancelled_preview_stops_before_producing_operations() {
        let f = Fixture::new("cancel-preview");
        f.file("photo.png", "image");
        let request = PlanRequest {
            source: f.inbox.to_string_lossy().into_owned(),
            group_by: GroupBy::Type,
            date_folders: DateFolders::None,
            destination: None,
            match_extension: None,
            match_category: None,
            skip_collisions: false,
            media: None,
            include_subfolders: false,
            screenshots_folder: false,
            rename_by_date: false,
            find_duplicates: false,
        };
        assert_eq!(
            plan_with_cancel(&request, &|| true).unwrap_err().code,
            ErrorCode::Cancelled
        );
        assert!(!f.inbox.join("Images").exists());
    }

    #[test]
    fn photos_sort_by_date_taken_and_leave_other_files_alone() {
        use crate::media::tests::{exif, jpeg_with, mp4_with};
        let f = Fixture::new("photos");
        f.bytes(
            "IMG_0001.jpg",
            &jpeg_with(&exif(false, 0x9003, "2019:07:15 10:30:00")),
        );
        f.file("screenshot.png", "no metadata");
        f.file("notes.txt", "not a photo");
        f.bytes("clip.mp4", &mp4_with(1_563_192_000, 0));
        let plan = f
            .request(
                GroupBy::Date,
                DateFolders::YearMonth,
                Some(MediaKind::Photos),
            )
            .unwrap();
        assert_eq!(plan.other_files, 2, "the text file and the video stay");
        assert!(plan.skipped.is_empty());
        let names: Vec<&str> = plan
            .operations
            .iter()
            .map(|o| o.file_name.as_str())
            .collect();
        assert_eq!(names, vec!["IMG_0001.jpg", "screenshot.png"]);
        let taken = &plan.operations[0];
        assert_eq!(taken.destination_folder, r"2019\07 - July");
        assert_eq!(taken.captured.as_deref(), Some("2019-07-15"));
        // Without a date taken, the local last-write date decides the folder,
        // and the preview shows that same date.
        let fallback = &plan.operations[1];
        assert_eq!(fallback.captured, None);
        let changed = &fallback.modified;
        assert!(
            fallback.destination_folder.starts_with(&format!(
                r"{}\{} - ",
                &changed[..4],
                &changed[5..7]
            )),
            "{} from {changed}",
            fallback.destination_folder
        );

        let result = f.apply(&plan);
        assert_eq!((result.moved, result.failed), (2, 0));
        assert!(f.inbox.join(r"2019\07 - July\IMG_0001.jpg").exists());
        assert!(f.inbox.join("notes.txt").exists() && f.inbox.join("clip.mp4").exists());
        let undone = undo(&UndoRequest {
            journal_directory: f.journal.to_string_lossy().into_owned(),
            batch_id: result.batch_id,
        })
        .unwrap();
        assert_eq!(undone.restored, 2);
        assert!(f.inbox.join("IMG_0001.jpg").exists() && !f.inbox.join("2019").exists());
    }

    #[test]
    fn videos_sort_by_recording_date() {
        use crate::media::tests::mp4_with;
        let f = Fixture::new("videos");
        f.bytes("clip.mp4", &mp4_with(1_563_192_000, 1));
        f.file("photo.jpg", "not a video");
        let plan = f
            .request(GroupBy::Date, DateFolders::Year, Some(MediaKind::Videos))
            .unwrap();
        assert_eq!((plan.operations.len(), plan.other_files), (1, 1));
        assert_eq!(plan.operations[0].destination_folder, "2019");
        assert_eq!(plan.operations[0].captured.as_deref(), Some("2019-07-15"));
    }

    #[test]
    fn exported_media_uses_the_filename_date_when_metadata_is_missing() {
        let f = Fixture::new("filename-date");
        f.file("IMG-20231014-WA0001.jpg", "no metadata");
        let plan = f
            .request(
                GroupBy::Date,
                DateFolders::YearMonth,
                Some(MediaKind::Photos),
            )
            .unwrap();
        assert_eq!(plan.operations[0].destination_folder, r"2023\10 - October");
    }

    #[test]
    fn videos_only_leaves_live_photo_motion_in_place() {
        let f = Fixture::new("live-video");
        f.file("IMG_1234.HEIC", "still");
        let video = f.file("IMG_1234.MOV", "motion");
        let plan = f
            .request(
                GroupBy::Date,
                DateFolders::YearMonth,
                Some(MediaKind::Videos),
            )
            .unwrap();
        assert!(plan.operations.is_empty());
        assert_eq!(plan.skipped[0].path, video.to_string_lossy());
    }

    #[test]
    fn live_photo_names_are_reserved_together_and_incomplete_approvals_fail() {
        let f = Fixture::new("live-pair");
        let photo = f.file("IMG_20231014_132205.HEIC", "still");
        let motion = f.file("IMG_20231014_132205.MOV", "motion");
        let sidecar = f.file("IMG_20231014_132205.HEIC.xmp", "edits");
        let folder = r"2023\10 - October\2023-10-14";
        fs::create_dir_all(f.inbox.join(folder)).unwrap();
        let collision = f.inbox.join(folder).join("2023-10-14 13.22.05.MOV");
        fs::write(&collision, "existing").unwrap();
        let mut request = f.media(MediaKind::PhotosAndVideos);
        request.date_folders = DateFolders::YearMonthDay;
        request.rename_by_date = true;
        let preview = plan(&request).unwrap();
        assert_eq!(preview.operations.len(), 3);
        let [primary, xmp, mov] = preview.operations.as_slice() else {
            unreachable!()
        };
        assert_eq!(primary.companion_ids, [xmp.id, mov.id]);
        assert_eq!(mov.companion_of, Some(primary.id));
        for (file, suffix) in [(primary, "HEIC"), (mov, "MOV"), (xmp, "HEIC.xmp")] {
            assert_eq!(file.destination_folder, folder);
            assert!(file.renamed, "{file:?}");
            assert!(
                file.destination
                    .ends_with(&format!("2023-10-14 13.22.05 (2).{suffix}")),
                "{file:?}"
            );
        }
        let mut approved = f.approved(&preview);
        approved.operations.truncate(1);
        assert_eq!(apply(&approved).unwrap_err().code, ErrorCode::Rejected);
        approved.operations = vec![ApplyOperation::from(mov)];
        assert_eq!(apply(&approved).unwrap_err().code, ErrorCode::Rejected);
        assert!(photo.exists() && motion.exists() && sidecar.exists());
        let applied = f.apply(&preview);
        assert_eq!((applied.moved, applied.failed), (3, 0));
        assert_eq!(fs::read_to_string(&collision).unwrap(), "existing");

        fs::write(&sidecar, "new edits").unwrap();
        let undo_request = UndoRequest {
            journal_directory: f.journal.to_string_lossy().into_owned(),
            batch_id: applied.batch_id,
        };
        let blocked = undo(&undo_request).unwrap();
        assert_eq!((blocked.restored, blocked.conflicts.len()), (0, 3));
        assert!(!photo.exists() && !motion.exists());
        assert_eq!(fs::read_to_string(&sidecar).unwrap(), "new edits");
        fs::remove_file(&sidecar).unwrap();
        assert_eq!(undo(&undo_request).unwrap().restored, 3);
        assert!(photo.exists() && motion.exists() && sidecar.exists());
    }

    #[test]
    fn a_changed_companion_blocks_the_entire_group_before_any_move() {
        let f = Fixture::new("changed-companion");
        let photo = f.file("IMG_1234.JPG", "still");
        let motion = f.file("IMG_1234.MOV", "motion");
        let preview = plan(&f.media(MediaKind::Photos)).unwrap();
        assert_eq!(preview.operations.len(), 2);
        fs::write(&motion, "edited motion").unwrap();
        let result = f.apply(&preview);
        assert_eq!((result.moved, result.failed), (0, 2));
        assert!(photo.exists() && motion.exists());
    }

    #[test]
    fn screenshots_use_the_metadata_date_before_the_filename() {
        let f = Fixture::new("screenshot-layout");
        f.bytes(
            "Screenshot 2023-10-14 132205.JPG",
            &media::tests::jpeg_with(&media::tests::exif(false, 0x9003, "2020:04:18 10:23:45")),
        );
        f.file("IMG-20231014-WA0001.jpg", "no clock time");
        let mut request = f.media(MediaKind::Photos);
        request.screenshots_folder = true;
        request.rename_by_date = true;
        let preview = plan(&request).unwrap();
        let [date_only, screenshot] = preview.operations.as_slice() else {
            unreachable!()
        };
        assert!(date_only.destination.ends_with("IMG-20231014-WA0001.jpg"));
        assert_eq!(screenshot.date_source, Some(DateSource::Metadata));
        assert_eq!(screenshot.taken_at.as_deref(), Some("2020-04-18T10:23:45"));
        assert!(
            screenshot
                .destination
                .ends_with(r"Screenshots\2020\04 - April\2020-04-18 10.23.45.JPG")
        );
        assert!(!screenshot.renamed, "intentional rename is not a clash");
    }

    #[test]
    fn duplicate_preview_matches_full_bytes_and_undo_restores_every_copy() {
        let f = Fixture::new("duplicates");
        let mut content = vec![b'a'; 200 * 1024];
        let original = f.bytes("video.mp4", &content);
        let copy = f.bytes("video - Copy.mp4", &content);
        content[70 * 1024] = b'b';
        let similar = f.bytes("similar.mp4", &content);
        let mut request = f.media(MediaKind::Videos);
        request.find_duplicates = true;
        let updates = std::cell::RefCell::new(Vec::new());
        let preview = plan_with_progress(&request, &|| false, &|update| {
            updates.borrow_mut().push(update)
        })
        .unwrap();
        let updates = updates.into_inner();
        let final_update = updates.last().unwrap();
        assert_eq!(final_update.stage, "hashing");
        assert_eq!((final_update.completed, final_update.total), (3, 3));
        assert_eq!(final_update.processed_bytes, content.len() as u64 * 3);
        assert_eq!(final_update.total_bytes, final_update.processed_bytes);
        assert_eq!(preview.duplicate_count, 1);
        assert_eq!(preview.duplicate_bytes, content.len() as u64);
        let operation = preview
            .operations
            .iter()
            .find(|file| file.kind == Some(OperationKind::Duplicate))
            .unwrap();
        let keeper = preview
            .operations
            .iter()
            .find(|file| Some(file.id) == operation.duplicate_of)
            .unwrap();
        assert_eq!(operation.file_name, "video - Copy.mp4");
        assert_eq!(keeper.file_name, "video.mp4");
        assert_eq!(operation.destination_folder, "Duplicates");
        let applied = f.apply(&preview);
        assert_eq!(applied.moved, 3);
        assert!(Path::new(&operation.destination).exists());
        let restored = undo(&UndoRequest {
            journal_directory: f.journal.to_string_lossy().into_owned(),
            batch_id: applied.batch_id,
        })
        .unwrap();
        assert_eq!(restored.restored, 3);
        assert_eq!(fs::read(original).unwrap(), fs::read(copy).unwrap());
        assert_eq!(fs::read(similar).unwrap(), content);
    }

    #[test]
    fn both_media_sorts_opt_in_to_nested_files_and_undo_to_the_original_folder() {
        let f = Fixture::new("nested-media");
        let nested = f.inbox.join(r"DCIM\100APPLE");
        fs::create_dir_all(&nested).unwrap();
        for folder in ["2023", "10 - October", "Screenshots", "Duplicates"] {
            fs::create_dir(f.inbox.join(folder)).unwrap();
            f.file(&format!(r"{folder}\already-sorted.jpg"), "sorted photo");
            f.file(&format!(r"{folder}\already-sorted.mp4"), "sorted video");
        }
        let outside = f.root.join("outside");
        fs::create_dir(&outside).unwrap();
        fs::write(outside.join("linked.jpg"), "outside").unwrap();
        std::os::windows::fs::symlink_dir(&outside, nested.join("link")).unwrap();
        for (media, extension) in [(MediaKind::Photos, "jpg"), (MediaKind::Videos, "mp4")] {
            let name = format!("fixture.{extension}");
            let file = f.file(&format!(r"DCIM\100APPLE\{name}"), "nested media");
            let mut request = PlanRequest {
                source: f.inbox.to_string_lossy().into_owned(),
                group_by: GroupBy::Date,
                date_folders: DateFolders::YearMonth,
                destination: None,
                match_extension: None,
                match_category: None,
                skip_collisions: false,
                media: Some(media),
                include_subfolders: false,
                screenshots_folder: false,
                rename_by_date: false,
                find_duplicates: false,
            };
            assert!(plan(&request).unwrap().operations.is_empty());
            request.include_subfolders = true;
            let preview = plan(&request).unwrap();
            assert_eq!(preview.operations.len(), 1);
            let operation = &preview.operations[0];
            assert_eq!(operation.relative_folder.as_deref(), Some(r"DCIM\100APPLE"));
            assert_eq!(operation.file_name, name);
            let applied = f.apply(&preview);
            assert_eq!(applied.moved, 1, "{applied:?}");
            assert!(!file.exists() && nested.is_dir());
            let undone = undo(&UndoRequest {
                journal_directory: f.journal.to_string_lossy().into_owned(),
                batch_id: applied.batch_id,
            })
            .unwrap();
            assert_eq!(undone.restored, 1);
            assert_eq!(fs::read_to_string(file).unwrap(), "nested media");
        }
        assert!(outside.join("linked.jpg").exists());
    }

    #[test]
    fn media_sorts_open_folders_with_many_other_files() {
        let f = Fixture::new("media-many-other-files");
        let nested = f.inbox.join("project");
        fs::create_dir(&nested).unwrap();
        let others = MAX_FILES + 50;
        for index in 0..others {
            fs::write(nested.join(format!("{index}.txt")), "").unwrap();
        }
        f.file(r"project\IMG-20231014.jpg", "photo");
        let mut request = f.media(MediaKind::Photos);
        request.include_subfolders = true;
        let preview = plan(&request).unwrap();
        assert_eq!(preview.operations.len(), 1);
        assert_eq!(preview.other_files, others);
    }

    #[test]
    fn apply_rejects_a_nested_parent_replaced_by_a_link() {
        let f = Fixture::new("nested-parent-changed");
        let nested = f.inbox.join("DCIM");
        fs::create_dir(&nested).unwrap();
        f.file(r"DCIM\IMG-20231014.jpg", "original");
        let mut request = f.media(MediaKind::Photos);
        request.include_subfolders = true;
        let preview = plan(&request).unwrap();
        assert_eq!(preview.operations.len(), 1);

        let outside = f.root.join("outside");
        fs::rename(&nested, &outside).unwrap();
        std::os::windows::fs::symlink_dir(&outside, &nested).unwrap();
        let applied = f.apply(&preview);
        assert_eq!((applied.moved, applied.failed), (0, 1));
        assert_eq!(
            fs::read_to_string(outside.join("IMG-20231014.jpg")).unwrap(),
            "original"
        );
    }

    #[test]
    fn media_sorting_requires_date_grouping() {
        let f = Fixture::new("media-group");
        let error = f
            .request(GroupBy::Type, DateFolders::None, Some(MediaKind::Photos))
            .unwrap_err();
        assert_eq!(error.code, ErrorCode::InvalidArgument);
        // Ordinary plans never report capture dates.
        f.bytes(
            "IMG_0001.jpg",
            &crate::media::tests::jpeg_with(&crate::media::tests::exif(
                true,
                0x9003,
                "2019:07:15 10:30:00",
            )),
        );
        let plan = f.plan(GroupBy::Date, DateFolders::YearMonth);
        assert_eq!(plan.operations[0].captured, None);
        assert_eq!(plan.other_files, 0);
    }

    #[test]
    fn media_sorts_ignore_non_media_shortcuts_and_desktop_ini() {
        let f = Fixture::new("media-non-media-ignored");
        f.file("desktop.ini", "[.ShellClassInfo]");
        f.file("ASSETS FOR EDITING.lnk", "shortcut");
        f.file("photo.jpg", "image");
        let plan = f
            .request(
                GroupBy::Date,
                DateFolders::YearMonth,
                Some(MediaKind::Photos),
            )
            .unwrap();
        assert_eq!(plan.operations.len(), 1);
        assert_eq!(plan.other_files, 2);
        assert!(plan.skipped.is_empty());
    }

    #[test]
    fn destination_links_are_never_followed() {
        let f = Fixture::new("linked-destination");
        f.file("photo.png", "image");
        let outside = f.root.join("outside");
        fs::create_dir(&outside).unwrap();
        std::os::windows::fs::symlink_dir(&outside, f.inbox.join("Images")).unwrap();
        let preview = f.plan(GroupBy::Type, DateFolders::None);
        assert!(preview.operations.is_empty());
        assert!(!outside.join("photo.png").exists());
    }
}
