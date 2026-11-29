//! Exact-content duplicate checks for the files in a media preview.
use std::collections::HashMap;
use std::io::{Read, Seek, SeekFrom};
use std::ptr::{null, null_mut};
use std::time::{Duration, Instant};

use cleanup_core::paths::DirectoryGuard;
use cleanup_core::{CoreError, Result};
use windows_sys::Win32::Security::Cryptography::{
    BCRYPT_HASH_HANDLE, BCRYPT_SHA256_ALG_HANDLE, BCryptCreateHash, BCryptDestroyHash,
    BCryptFinishHash, BCryptHashData,
};

use crate::{
    Asset, DateSource, PlanProgress, SkippedFile, check_file, check_preview_cancelled, pairing,
    skipped_path,
};

const SAMPLE_BYTES: u64 = 64 * 1024;
const BUFFER_BYTES: usize = 1024 * 1024;
type Digest = [u8; 32];

struct Sha256(BCRYPT_HASH_HANDLE);

impl Sha256 {
    fn new() -> std::result::Result<Self, String> {
        let mut handle = null_mut();
        // Windows allocates hash state when no caller-owned buffer is supplied.
        let status = unsafe {
            BCryptCreateHash(
                BCRYPT_SHA256_ALG_HANDLE,
                &mut handle,
                null_mut(),
                0,
                null(),
                0,
                0,
            )
        };
        Self::check(status)?;
        Ok(Self(handle))
    }

    fn update(&mut self, bytes: &[u8]) -> std::result::Result<(), String> {
        // Input does not outlive this call, and callers use a bounded buffer.
        Self::check(unsafe { BCryptHashData(self.0, bytes.as_ptr(), bytes.len() as u32, 0) })
    }

    fn finish(self) -> std::result::Result<Digest, String> {
        let mut digest = [0; 32];
        Self::check(unsafe {
            BCryptFinishHash(self.0, digest.as_mut_ptr(), digest.len() as u32, 0)
        })?;
        Ok(digest)
    }

    fn check(status: i32) -> std::result::Result<(), String> {
        if status < 0 {
            Err(format!("Windows SHA-256 failed (0x{:08X}).", status as u32))
        } else {
            Ok(())
        }
    }
}

impl Drop for Sha256 {
    fn drop(&mut self) {
        // The constructor only returns a successfully initialized handle.
        unsafe { BCryptDestroyHash(self.0) };
    }
}

fn fingerprint(
    asset: &Asset,
    members: &[usize],
    full: bool,
    buffer: &mut [u8],
    cancel: &dyn Fn() -> bool,
    on_read: &mut dyn FnMut(u64),
) -> std::result::Result<Digest, String> {
    let _guard = DirectoryGuard::parents(&asset.primary().path)?;
    let mut hash = Sha256::new()?;
    for &member in members {
        let expected = &asset.files[member];
        let file = check_file(&expected.path, Some(expected.identity))?;
        let mut reader = file.reader();
        let size = expected.identity.size_bytes;
        let mut read = |start: u64, len: u64| -> std::result::Result<(), String> {
            reader
                .seek(SeekFrom::Start(start))
                .map_err(|e| e.to_string())?;
            let mut remaining = len;
            while remaining > 0 {
                check_preview_cancelled(cancel).map_err(|e| e.message)?;
                let chunk = remaining.min(buffer.len() as u64) as usize;
                reader
                    .read_exact(&mut buffer[..chunk])
                    .map_err(|e| e.to_string())?;
                hash.update(&buffer[..chunk])?;
                remaining -= chunk as u64;
                on_read(chunk as u64);
            }
            Ok(())
        };
        if full || size <= SAMPLE_BYTES * 2 {
            read(0, size)?;
        } else {
            read(0, SAMPLE_BYTES)?;
            read(size - SAMPLE_BYTES, SAMPLE_BYTES)?;
        }
    }
    hash.finish()
}

type Groups = Vec<Vec<usize>>;

pub(crate) struct Matches {
    pub(crate) keeper: Vec<Option<usize>>,
    pub(crate) unavailable: Vec<bool>,
}

struct DuplicateScan<'a> {
    assets: &'a [Asset],
    members: Vec<Vec<usize>>,
    cancel: &'a dyn Fn() -> bool,
    progress: &'a dyn Fn(PlanProgress),
    skipped: &'a mut Vec<SkippedFile>,
    unavailable: Vec<bool>,
    buffer: Vec<u8>,
}

impl DuplicateScan<'_> {
    fn hash_groups(&mut self, groups: Groups, full: bool) -> Result<Groups> {
        let total = groups.iter().map(Vec::len).sum();
        if total == 0 {
            return Ok(Vec::new());
        }
        let bytes_for = |asset: &Asset| {
            asset.files.iter().fold(0u64, |bytes, file| {
                let size = file.identity.size_bytes;
                bytes.saturating_add(if full {
                    size
                } else {
                    size.min(SAMPLE_BYTES * 2)
                })
            })
        };
        let mut update = PlanProgress {
            stage: if full { "hashing" } else { "sampling" },
            completed: 0,
            total,
            processed_bytes: 0,
            total_bytes: groups.iter().flatten().fold(0u64, |bytes, &index| {
                bytes.saturating_add(bytes_for(&self.assets[index]))
            }),
        };
        (self.progress)(update);
        let mut last_report = Instant::now();
        let mut matches = Vec::new();
        for group in groups {
            let mut hashes = HashMap::<Digest, Vec<usize>>::new();
            for index in group {
                check_preview_cancelled(self.cancel)?;
                let asset = &self.assets[index];
                let before = update.processed_bytes;
                match fingerprint(
                    asset,
                    &self.members[index],
                    full,
                    &mut self.buffer,
                    self.cancel,
                    &mut |bytes| {
                        update.processed_bytes = update.processed_bytes.saturating_add(bytes);
                        if last_report.elapsed() >= Duration::from_millis(250) {
                            (self.progress)(update);
                            last_report = Instant::now();
                        }
                    },
                ) {
                    Ok(hash) => hashes.entry(hash).or_default().push(index),
                    Err(error) => {
                        check_preview_cancelled(self.cancel)?;
                        let read = update.processed_bytes - before;
                        update.total_bytes = update
                            .total_bytes
                            .saturating_sub(bytes_for(asset).saturating_sub(read));
                        self.unavailable[index] = true;
                        self.skipped.extend(asset.files.iter().map(|file| {
                            skipped_path(
                                &file.path,
                                format!("Couldn't check for duplicates. {error}"),
                            )
                        }));
                    }
                }
                update.completed += 1;
                if update.completed == total || update.completed % 16 == 0 {
                    (self.progress)(update);
                    last_report = Instant::now();
                }
            }
            matches.extend(hashes.into_values().filter(|matching| matching.len() > 1));
        }
        Ok(matches)
    }
}

fn copy_name(stem: &str) -> bool {
    let name = stem.to_ascii_lowercase();
    name.starts_with("copy of ")
        || name.ends_with(" - copy")
        || name
            .strip_suffix(')')
            .and_then(|stem| stem.rsplit_once(" ("))
            .is_some_and(|(_, number)| {
                !number.is_empty() && number.bytes().all(|b| b.is_ascii_digit())
            })
}

pub(crate) fn classify(
    assets: &[Asset],
    skipped: &mut Vec<SkippedFile>,
    cancel: &dyn Fn() -> bool,
    progress: &dyn Fn(PlanProgress),
) -> Result<Matches> {
    // Pair sizes with their role so distinct motion clips or edits never
    // become duplicates solely because the still image is identical.
    let mut by_size = HashMap::<Vec<(String, u64)>, Vec<usize>>::new();
    let mut members = Vec::with_capacity(assets.len());
    for (index, asset) in assets.iter().enumerate() {
        check_preview_cancelled(cancel)?;
        let primary = asset.primary();
        let mut companions: Vec<_> = asset
            .files
            .iter()
            .enumerate()
            .skip(1)
            .map(|(offset, file)| {
                (
                    pairing::suffix(&file.path, &primary.path).to_lowercase(),
                    file.identity.size_bytes,
                    offset,
                )
            })
            .collect();
        companions.sort_unstable();
        let signature = std::iter::once((String::new(), primary.identity.size_bytes))
            .chain(
                companions
                    .iter()
                    .map(|(suffix, size, _)| (suffix.clone(), *size)),
            )
            .collect();
        by_size.entry(signature).or_default().push(index);
        members.push(
            std::iter::once(0)
                .chain(companions.into_iter().map(|(_, _, offset)| offset))
                .collect(),
        );
    }
    let candidates = by_size
        .into_values()
        .filter(|group| group.len() > 1)
        .collect();
    let mut scan = DuplicateScan {
        assets,
        members,
        cancel,
        progress,
        skipped,
        unavailable: vec![false; assets.len()],
        buffer: vec![0; BUFFER_BYTES],
    };
    let sampled = scan.hash_groups(candidates, false)?;
    let mut keeper = vec![None; assets.len()];
    for group in scan.hash_groups(sampled, true)? {
        let original = group
            .iter()
            .copied()
            .min_by_key(|&index| {
                let asset = &assets[index];
                let file = asset.primary();
                (
                    copy_name(crate::filename_stem(&file.path)),
                    asset.date_source != DateSource::Metadata,
                    file.identity.modified_ticks,
                    file.path.as_os_str().len(),
                    index,
                )
            })
            .ok_or_else(|| CoreError::invalid("Empty duplicate group."))?;
        for index in group.into_iter().filter(|&index| index != original) {
            keeper[index] = Some(original);
        }
    }
    Ok(Matches {
        keeper,
        unavailable: scan.unavailable,
    })
}
