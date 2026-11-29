//! Associates media files only with siblings in the same source folder.
use std::collections::HashMap;
use std::fs::Metadata;
use std::path::{Path, PathBuf};

use crate::media::MediaKind;
use crate::{extension, filename_stem};

#[derive(Default)]
pub(crate) struct Pairing {
    pub(crate) parent: Option<usize>,
    pub(crate) companions: Vec<usize>,
    pub(crate) ambiguous: bool,
}

fn key(path: &Path, name: &str) -> (PathBuf, String) {
    (
        path.parent().unwrap_or_else(|| Path::new("")).to_path_buf(),
        name.to_lowercase(),
    )
}

pub(crate) fn pair(entries: &[(PathBuf, Metadata)]) -> Vec<Pairing> {
    let mut result: Vec<_> = entries.iter().map(|_| Pairing::default()).collect();
    let mut by_stem: HashMap<_, Vec<(usize, String)>> = HashMap::new();
    let mut by_name = HashMap::new();
    for (index, (path, metadata)) in entries.iter().enumerate() {
        let ext = extension(path);
        if !metadata.is_dir() && MediaKind::PhotosAndVideos.includes(&ext) {
            by_name.insert(
                key(
                    path,
                    &path.file_name().unwrap_or_default().to_string_lossy(),
                ),
                index,
            );
            by_stem
                .entry(key(path, filename_stem(path)))
                .or_default()
                .push((index, ext));
        }
    }
    let by_extension = |motion: bool| {
        entries
            .iter()
            .enumerate()
            .filter(move |(_, (path, _))| (extension(path) == "mov") == motion)
    };
    for (index, (path, metadata)) in by_extension(true).chain(by_extension(false)) {
        if metadata.is_dir() {
            continue;
        }
        let stem = filename_stem(path);
        let matching = |stem: &str, accepts: fn(&str) -> bool| -> Vec<usize> {
            by_stem
                .get(&key(path, stem))
                .into_iter()
                .flatten()
                .filter_map(|(index, ext)| accepts(ext).then_some(*index))
                .collect()
        };
        let ext = extension(path);
        let mut candidates = match ext.as_str() {
            "mov" => matching(stem, |ext| matches!(ext, "heic" | "heif" | "jpg" | "jpeg")),
            "xmp" => by_name
                .get(&key(path, stem))
                .map_or_else(|| matching(stem, |_| true), |&primary| vec![primary]),
            "aae" => {
                let photos = |ext: &str| MediaKind::Photos.includes(ext);
                let mut candidates = matching(stem, photos);
                if candidates.is_empty() {
                    let lower = stem.to_ascii_lowercase();
                    if let Some(number) = lower.strip_prefix("img_o").filter(|text| {
                        !text.is_empty() && text.bytes().all(|byte| byte.is_ascii_digit())
                    }) {
                        candidates = matching(&format!("img_e{number}"), photos);
                        if candidates.is_empty() {
                            candidates = matching(&format!("img_{number}"), photos);
                        }
                    }
                }
                candidates
            }
            "thm" | "lrv" => matching(stem, |ext| MediaKind::Videos.includes(ext)),
            _ => continue,
        };
        if ext == "xmp" && candidates.len() > 1 {
            for candidate in &mut candidates {
                *candidate = result[*candidate].parent.unwrap_or(*candidate);
            }
            candidates.sort_unstable();
            candidates.dedup();
        }
        match candidates.as_slice() {
            [primary] => result[index].parent = Some(*primary),
            [] => {}
            _ => {
                result[index].ambiguous = true;
                for primary in candidates {
                    result[primary].ambiguous = true;
                }
            }
        }
    }
    // XMP and camera sidecars can belong to the MOV half of a Live Photo.
    // Flatten that relationship so approval and cancellation treat it as one group.
    for index in 0..result.len() {
        if let Some(parent) = result[index].parent {
            let primary = result[parent].parent.unwrap_or(parent);
            result[index].parent = Some(primary);
            result[primary].companions.push(index);
            result[primary].ambiguous |= result[parent].ambiguous || result[index].ambiguous;
        }
    }
    result
}

/// Preserve the case and the entire suffix of a double-extension sidecar.
pub(crate) fn suffix(path: &Path, primary: &Path) -> String {
    let stem = filename_stem(primary);
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    if !stem.is_empty()
        && name.as_bytes().get(stem.len()) == Some(&b'.')
        && name
            .get(..stem.len())
            .is_some_and(|prefix| prefix.to_lowercase() == stem.to_lowercase())
    {
        return name[stem.len()..].to_owned();
    }
    path.extension()
        .map(|ext| format!(".{}", ext.to_string_lossy()))
        .unwrap_or_default()
}
