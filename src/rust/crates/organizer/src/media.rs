//! Capture dates for photo and video sorting.
//!
//! Only metadata is read: a JPEG's segments before the image data, a TIFF or
//! HEIF directory, PNG and WebP chunk headers, or the MP4/QuickTime movie
//! header. Image and video data is never decoded. Every offset is checked
//! against the file, so a damaged or unusual file yields `None` and is sorted
//! by its last-write date instead.

use std::io::{Cursor, Read, Seek, SeekFrom};

use cleanup_core::time::days_in_month;
use serde::{Deserialize, Serialize};

use crate::category::{Category, categorize};

/// Largest metadata block read into memory. A JPEG APP1 segment is at most
/// 64 KiB and a HEIF `meta` box is normally a few kilobytes.
const MAX_BLOCK: u64 = 1024 * 1024;
/// Boxes, chunks, segments, or directory entries examined before giving up.
const MAX_STEPS: usize = 256;
/// Seconds between the QuickTime epoch (1904-01-01) and the Unix epoch.
const QUICKTIME_UNIX_OFFSET: u64 = 2_082_844_800;

const EXIF_IFD_POINTER: u16 = 0x8769;
const DATE_TIME_ORIGINAL: u16 = 0x9003;
const DATE_TIME_DIGITIZED: u16 = 0x9004;
const ASCII: u16 = 2;

/// Which files a photo or video sort picks up.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum MediaKind {
    Photos,
    Videos,
    PhotosAndVideos,
}

impl MediaKind {
    /// Whether a lower-case extension belongs to this sort. Icons, vector art,
    /// and layered design files are images, but not photos.
    pub fn includes(self, extension: &str) -> bool {
        match self {
            MediaKind::Photos => {
                categorize(extension) == Category::Images
                    && !matches!(extension, "svg" | "ico" | "psd")
            }
            MediaKind::Videos => categorize(extension) == Category::Videos,
            MediaKind::PhotosAndVideos => {
                MediaKind::Photos.includes(extension) || MediaKind::Videos.includes(extension)
            }
        }
    }
}

/// Calendar date a camera recorded for a photo or video.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CaptureDate {
    pub year: i64,
    pub month: u32,
    pub day: u32,
}

impl CaptureDate {
    pub(crate) fn new(year: i64, month: u32, day: u32) -> Option<Self> {
        ((1900..=2200).contains(&year)
            && (1..=12).contains(&month)
            && (1..=days_in_month(year, month)).contains(&day))
        .then_some(Self { year, month, day })
    }

    pub fn iso(self) -> String {
        format!("{:04}-{:02}-{:02}", self.year, self.month, self.day)
    }
}

/// Local calendar time, with a date even when the clock time was omitted.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CaptureTime {
    pub date: CaptureDate,
    pub time: Option<(u32, u32, u32)>,
}

impl CaptureTime {
    pub fn iso(self) -> Option<String> {
        let (hour, minute, second) = self.time?;
        Some(format!(
            "{}T{hour:02}:{minute:02}:{second:02}",
            self.date.iso()
        ))
    }
}

fn clock(hour: u32, minute: u32, second: u32) -> Option<(u32, u32, u32)> {
    (hour < 24 && minute < 60 && second < 60).then_some((hour, minute, second))
}

fn number(digits: &[u8]) -> Option<u32> {
    (!digits.is_empty() && digits.iter().all(u8::is_ascii_digit))
        .then(|| std::str::from_utf8(digits).ok()?.parse().ok())
        .flatten()
}

pub fn filename_time(stem: &str, next_year: i64) -> Option<CaptureTime> {
    let bytes = stem.as_bytes();
    for start in 0..bytes.len() {
        if !bytes[start].is_ascii_digit() || (start > 0 && bytes[start - 1].is_ascii_digit()) {
            continue;
        }
        let tail = &bytes[start..];
        let (month, day, end) = if tail.get(4) == Some(&b'-') && tail.get(7) == Some(&b'-') {
            (5..7, 8..10, 10)
        } else {
            (4..6, 6..8, 8)
        };
        if tail.get(end).is_some_and(u8::is_ascii_digit) {
            continue;
        }
        let Some(date) = (|| {
            let year = i64::from(number(tail.get(..4)?)?);
            if !(1990..=next_year).contains(&year) {
                return None;
            }
            CaptureDate::new(year, number(tail.get(month)?)?, number(tail.get(day)?)?)
        })() else {
            continue;
        };
        let remaining = &tail[end..];
        let time = remaining
            .strip_prefix(b" at ")
            .or_else(|| {
                remaining
                    .first()
                    .filter(|byte| b" _-T".contains(byte))
                    .map(|_| &remaining[1..])
            })
            .and_then(|text| filename_clock(text, bytes.starts_with(b"PXL_")));
        return Some(CaptureTime { date, time });
    }
    None
}

fn filename_clock(text: &[u8], pixel: bool) -> Option<(u32, u32, u32)> {
    if let Some(separator @ (b'.' | b'-')) = text.get(2).copied() {
        if text.get(5) != Some(&separator) || text.get(8).is_some_and(u8::is_ascii_digit) {
            return None;
        }
        return clock(
            number(text.get(..2)?)?,
            number(text.get(3..5)?)?,
            number(text.get(6..8)?)?,
        );
    }
    let digits = text.iter().take_while(|byte| byte.is_ascii_digit()).count();
    if digits != 6 && !(pixel && digits == 9) {
        return None;
    }
    clock(
        number(&text[..2])?,
        number(&text[2..4])?,
        number(&text[4..6])?,
    )
}

/// Decode bounded container metadata. EXIF and AVI dates are already local.
/// Container timestamps in UTC use the supplied FILETIME conversion.
pub fn capture_time<R: Read + Seek>(
    file: &mut R,
    extension: &str,
    local_time: impl Fn(u64) -> Option<CaptureTime>,
) -> Option<CaptureTime> {
    match extension {
        "jpg" | "jpeg" | "jfif" => {
            let end = file.seek(SeekFrom::End(0)).ok()?;
            jpeg(file, 0, end)
        }
        "tif" | "tiff" | "dng" | "cr2" | "nef" | "arw" | "raw" | "orf" | "rw2" | "pef" | "srw"
        | "nrw" => {
            let end = file.seek(SeekFrom::End(0)).ok()?;
            tiff(file, 0, end)
        }
        "cr3" => cr3(file),
        "raf" => raf(file),
        "heic" | "heif" | "avif" => heif(file),
        "png" => png(file),
        "webp" => webp(file),
        "mp4" | "mov" | "m4v" | "3gp" | "3g2" => quicktime(file, local_time),
        "mkv" | "webm" => matroska_ticks(file).and_then(local_time),
        "avi" => avi(file),
        "wmv" | "asf" => asf_ticks(file).and_then(local_time),
        _ => None,
    }
}

fn read_at<R: Read + Seek>(r: &mut R, offset: u64, buffer: &mut [u8]) -> Option<()> {
    r.seek(SeekFrom::Start(offset)).ok()?;
    r.read_exact(buffer).ok()
}

fn read_block<R: Read + Seek>(r: &mut R, offset: u64, len: u64) -> Option<Vec<u8>> {
    if len > MAX_BLOCK {
        return None;
    }
    let mut data = vec![0; len as usize];
    read_at(r, offset, &mut data)?;
    Some(data)
}

fn exif_in(data: &[u8]) -> Option<CaptureTime> {
    tiff(&mut Cursor::new(data), 0, data.len() as u64)
}

fn jpeg<R: Read + Seek>(r: &mut R, start: u64, end: u64) -> Option<CaptureTime> {
    let mut marker = [0u8; 4];
    read_at(r, start, &mut marker[..2])?;
    if marker[..2] != [0xFF, 0xD8] {
        return None;
    }
    let mut at = start + 2;
    for _ in 0..MAX_STEPS {
        if at.checked_add(4)? > end {
            return None;
        }
        read_at(r, at, &mut marker)?;
        // Metadata always precedes the start of scan and the end of the image.
        if marker[0] != 0xFF || matches!(marker[1], 0xDA | 0xD9) {
            return None;
        }
        let len = u64::from(u16::from_be_bytes([marker[2], marker[3]]));
        if len < 2 || at.checked_add(2 + len)? > end {
            return None;
        }
        // APP1 holds EXIF, but also XMP, so keep looking after a miss.
        if marker[1] == 0xE1 {
            let segment = read_block(r, at + 4, len - 2)?;
            if let Some(date) = segment.strip_prefix(b"Exif\0\0").and_then(exif_in) {
                return Some(date);
            }
        }
        at += 2 + len;
    }
    None
}

#[derive(Clone, Copy)]
struct Order {
    big_endian: bool,
}

impl Order {
    fn u16(self, bytes: &[u8]) -> u16 {
        let bytes = [bytes[0], bytes[1]];
        if self.big_endian {
            u16::from_be_bytes(bytes)
        } else {
            u16::from_le_bytes(bytes)
        }
    }

    fn u32(self, bytes: &[u8]) -> u32 {
        let bytes = [bytes[0], bytes[1], bytes[2], bytes[3]];
        if self.big_endian {
            u32::from_be_bytes(bytes)
        } else {
            u32::from_le_bytes(bytes)
        }
    }
}

struct Entry {
    tag: u16,
    kind: u16,
    count: u32,
    value: u32,
}

fn ifd<R: Read + Seek>(
    r: &mut R,
    base: u64,
    end: u64,
    offset: u32,
    order: Order,
) -> Option<Vec<Entry>> {
    let start = base.checked_add(u64::from(offset))?;
    let mut count = [0u8; 2];
    if start.checked_add(2)? > end {
        return None;
    }
    read_at(r, start, &mut count)?;
    let len = 12 * order.u16(&count).min(MAX_STEPS as u16) as u64;
    if start.checked_add(2 + len)? > end {
        return None;
    }
    let data = read_block(r, start + 2, len)?;
    Some(
        data.chunks_exact(12)
            .map(|e| Entry {
                tag: order.u16(&e[0..2]),
                kind: order.u16(&e[2..4]),
                count: order.u32(&e[4..8]),
                value: order.u32(&e[8..12]),
            })
            .collect(),
    )
}

fn tiff_header<R: Read + Seek>(r: &mut R, base: u64, end: u64) -> Option<(Order, u32)> {
    let mut header = [0u8; 8];
    if base.checked_add(8)? > end {
        return None;
    }
    read_at(r, base, &mut header)?;
    let order = match &header[..4] {
        b"II*\0" | b"IIRO" | b"IIRS" | b"IIU\0" => Order { big_endian: false },
        b"MM\0*" | b"MMOR" => Order { big_endian: true },
        _ => return None,
    };
    Some((order, order.u32(&header[4..8])))
}

/// DateTimeOriginal or DateTimeDigitized. IFD0 DateTime records the last edit.
fn tiff<R: Read + Seek>(r: &mut R, base: u64, end: u64) -> Option<CaptureTime> {
    let (order, ifd0) = tiff_header(r, base, end)?;
    let exif = ifd(r, base, end, ifd0, order)?
        .into_iter()
        .find(|e| e.tag == EXIF_IFD_POINTER && e.kind == 4 && e.count == 1)?
        .value;
    exif_directory(r, base, end, exif, order)
}

fn exif_directory<R: Read + Seek>(
    r: &mut R,
    base: u64,
    end: u64,
    offset: u32,
    order: Order,
) -> Option<CaptureTime> {
    let entries = ifd(r, base, end, offset, order)?;
    [DATE_TIME_ORIGINAL, DATE_TIME_DIGITIZED]
        .into_iter()
        .find_map(|tag| {
            let entry = entries
                .iter()
                .find(|e| e.tag == tag && e.kind == ASCII && e.count >= 20)?;
            let at = base.checked_add(u64::from(entry.value))?;
            let mut text = [0u8; 19];
            if at.checked_add(19)? > end {
                return None;
            }
            read_at(r, at, &mut text)?;
            exif_time(&text)
        })
}

fn exif_time(text: &[u8; 19]) -> Option<CaptureTime> {
    if text[4] != b':' || text[7] != b':' {
        return None;
    }
    let date = CaptureDate::new(
        i64::from(number(&text[0..4])?),
        number(&text[5..7])?,
        number(&text[8..10])?,
    )?;
    let time = (|| {
        if text[10] != b' ' || text[13] != b':' || text[16] != b':' {
            return None;
        }
        clock(
            number(&text[11..13])?,
            number(&text[14..16])?,
            number(&text[17..19])?,
        )
    })();
    Some(CaptureTime { date, time })
}

fn raf<R: Read + Seek>(r: &mut R) -> Option<CaptureTime> {
    let end = r.seek(SeekFrom::End(0)).ok()?;
    let mut header = [0u8; 92];
    read_at(r, 0, &mut header)?;
    if &header[..16] != b"FUJIFILMCCD-RAW " {
        return None;
    }
    let offset = u64::from(u32::from_be_bytes(header[84..88].try_into().ok()?));
    let length = u64::from(u32::from_be_bytes(header[88..92].try_into().ok()?));
    let jpeg_end = offset.checked_add(length)?;
    if offset < header.len() as u64 || length < 2 || jpeg_end > end {
        return None;
    }
    jpeg(r, offset, jpeg_end)
}

/// Content range of the first `kind` box among the ISO base media boxes
/// that fill `from..to`.
fn find_box<R: Read + Seek>(r: &mut R, from: u64, to: u64, kind: &[u8; 4]) -> Option<(u64, u64)> {
    let mut at = from;
    for _ in 0..MAX_STEPS {
        let mut header = [0u8; 8];
        if at + 8 > to {
            return None;
        }
        read_at(r, at, &mut header)?;
        let (size, content) = match u32::from_be_bytes([header[0], header[1], header[2], header[3]])
        {
            0 => (to - at, at + 8),
            1 => {
                let mut large = [0u8; 8];
                if at + 16 > to {
                    return None;
                }
                read_at(r, at + 8, &mut large)?;
                (u64::from_be_bytes(large), at + 16)
            }
            size => (u64::from(size), at + 8),
        };
        let end = at.checked_add(size)?;
        if end < content || end > to {
            return None;
        }
        if &header[4..8] == kind {
            return Some((content, end));
        }
        at = end;
    }
    None
}

/// Canon CR3 holds a standalone EXIF directory in moov/uuid/CMT2.
fn cr3<R: Read + Seek>(r: &mut R) -> Option<CaptureTime> {
    const CANON_UUID: [u8; 16] =
        *b"\x85\xc0\xb6\x87\x82\x0f\x11\xe0\x81\x11\xf4\xce\x46\x2b\x6a\x48";
    let end = r.seek(SeekFrom::End(0)).ok()?;
    let (mut at, end) = find_box(r, 0, end, b"moov")?;
    for _ in 0..MAX_STEPS {
        let (start, stop) = find_box(r, at, end, b"uuid")?;
        if stop - start >= 16 {
            let mut uuid = [0; 16];
            read_at(r, start, &mut uuid)?;
            if uuid == CANON_UUID {
                let (base, end) = find_box(r, start + 16, stop, b"CMT2")?;
                let (order, offset) = tiff_header(r, base, end)?;
                return exif_directory(r, base, end, offset, order);
            }
        }
        at = stop;
    }
    None
}

/// Reads big-endian fields from an in-memory box.
struct Fields<'a> {
    data: &'a [u8],
    at: usize,
}

impl<'a> Fields<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self { data, at: 0 }
    }

    fn take(&mut self, len: usize) -> Option<&'a [u8]> {
        let bytes = self.data.get(self.at..self.at.checked_add(len)?)?;
        self.at += len;
        Some(bytes)
    }

    /// An unsigned field of 0, 1, 2, 4, or 8 bytes.
    fn uint(&mut self, len: usize) -> Option<u64> {
        if !matches!(len, 0 | 1 | 2 | 4 | 8) {
            return None;
        }
        Some(
            self.take(len)?
                .iter()
                .fold(0u64, |value, byte| (value << 8) | u64::from(*byte)),
        )
    }
}

/// Content of the first `kind` box among the boxes in `data`, starting at `from`.
fn child_box<'a>(data: &'a [u8], from: usize, kind: &[u8; 4]) -> Option<(&'a [u8], usize)> {
    let (start, end) = find_box(&mut Cursor::new(data), from as u64, data.len() as u64, kind)?;
    Some((data.get(start as usize..end as usize)?, end as usize))
}

fn heif<R: Read + Seek>(r: &mut R) -> Option<CaptureTime> {
    let len = r.seek(SeekFrom::End(0)).ok()?;
    let (start, end) = find_box(r, 0, len, b"meta")?;
    // `meta` is a full box: a version and flags precede its children.
    let meta = read_block(r, start + 4, end.checked_sub(start + 4)?)?;
    let item = exif_item(child_box(&meta, 0, b"iinf")?.0)?;
    let (offset, length) = item_location(child_box(&meta, 0, b"iloc")?.0, item)?;
    let data = read_block(r, offset, length)?;
    // The item starts with the distance from its next byte to the TIFF header.
    let skip = Fields::new(&data).uint(4)? as usize;
    exif_in(data.get(4usize.checked_add(skip)?..)?)
}

/// ID of the EXIF item listed in an `iinf` box.
fn exif_item(iinf: &[u8]) -> Option<u32> {
    let mut fields = Fields::new(iinf);
    let version = fields.uint(4)? >> 24;
    fields.take(if version == 0 { 2 } else { 4 })?;
    let entries = &iinf[fields.at..];
    let mut from = 0;
    for _ in 0..MAX_STEPS {
        let (infe, end) = child_box(entries, from, b"infe")?;
        let mut infe = Fields::new(infe);
        let version = infe.uint(4)? >> 24;
        // Versions 0 and 1 predate item types and cannot name an EXIF item.
        if version >= 2 {
            let id = infe.uint(if version == 2 { 2 } else { 4 })? as u32;
            infe.take(2)?;
            if infe.take(4)? == b"Exif" {
                return Some(id);
            }
        }
        from = end;
    }
    None
}

/// File offset and length of an item's first extent, from an `iloc` box.
/// Items built from other items or stored in another file are not followed.
fn item_location(iloc: &[u8], item: u32) -> Option<(u64, u64)> {
    let mut fields = Fields::new(iloc);
    let version = fields.uint(4)? >> 24;
    let sizes = fields.uint(2)?;
    let (offset_size, length_size) = ((sizes >> 12) as usize, ((sizes >> 8) & 15) as usize);
    let base_offset_size = ((sizes >> 4) & 15) as usize;
    let index_size = if matches!(version, 1 | 2) {
        (sizes & 15) as usize
    } else {
        0
    };
    let id_size = if version < 2 { 2 } else { 4 };
    let count = fields.uint(id_size)?;
    for _ in 0..count.min(MAX_STEPS as u64 * 16) {
        let id = fields.uint(id_size)?;
        let method = if matches!(version, 1 | 2) {
            fields.uint(2)? & 15
        } else {
            0
        };
        let reference = fields.uint(2)?;
        let base = fields.uint(base_offset_size)?;
        let extents = fields.uint(2)?;
        let mut first = None;
        for _ in 0..extents {
            fields.uint(index_size)?;
            let offset = fields.uint(offset_size)?;
            let length = fields.uint(length_size)?;
            first.get_or_insert((offset, length));
        }
        if id == u64::from(item) {
            let (offset, length) = first?;
            return (method == 0 && reference == 0 && length > 0)
                .then_some((base.checked_add(offset)?, length));
        }
    }
    None
}

fn png<R: Read + Seek>(r: &mut R) -> Option<CaptureTime> {
    let mut signature = [0u8; 8];
    read_at(r, 0, &mut signature)?;
    if &signature != b"\x89PNG\r\n\x1a\n" {
        return None;
    }
    let mut at = 8u64;
    for _ in 0..MAX_STEPS {
        let mut header = [0u8; 8];
        read_at(r, at, &mut header)?;
        let len = u64::from(u32::from_be_bytes([
            header[0], header[1], header[2], header[3],
        ]));
        match &header[4..8] {
            b"eXIf" => return exif_in(&read_block(r, at + 8, len)?),
            b"IEND" => return None,
            _ => at += 12 + len,
        }
    }
    None
}

fn webp<R: Read + Seek>(r: &mut R) -> Option<CaptureTime> {
    let mut header = [0u8; 12];
    read_at(r, 0, &mut header)?;
    if &header[0..4] != b"RIFF" || &header[8..12] != b"WEBP" {
        return None;
    }
    let end = 8 + u64::from(u32::from_le_bytes([
        header[4], header[5], header[6], header[7],
    ]));
    let mut at = 12u64;
    for _ in 0..MAX_STEPS {
        let mut chunk = [0u8; 8];
        if at + 8 > end {
            return None;
        }
        read_at(r, at, &mut chunk)?;
        let len = u64::from(u32::from_le_bytes([chunk[4], chunk[5], chunk[6], chunk[7]]));
        if &chunk[0..4] == b"EXIF" {
            let data = read_block(r, at + 8, len)?;
            // Some writers keep the JPEG-style prefix; the format leaves it out.
            return exif_in(data.strip_prefix(b"Exif\0\0").unwrap_or(&data));
        }
        at += 8 + len + (len & 1);
    }
    None
}

/// Creation time from the movie header. Writers that leave it unset use 0,
/// which is 1904, or Unix time 0; both are rejected.
fn quicktime<R: Read + Seek>(
    r: &mut R,
    local_time: impl Fn(u64) -> Option<CaptureTime>,
) -> Option<CaptureTime> {
    let len = r.seek(SeekFrom::End(0)).ok()?;
    let (moov, moov_end) = find_box(r, 0, len, b"moov")?;
    let (mvhd, mvhd_end) = find_box(r, moov, moov_end, b"mvhd")?;
    let mut head = [0u8; 12];
    if mvhd + 12 > mvhd_end {
        return None;
    }
    read_at(r, mvhd, &mut head)?;
    let seconds = match head[0] {
        0 => u64::from(u32::from_be_bytes([head[4], head[5], head[6], head[7]])),
        1 => u64::from_be_bytes([
            head[4], head[5], head[6], head[7], head[8], head[9], head[10], head[11],
        ]),
        _ => return None,
    };
    let unix = seconds.checked_sub(QUICKTIME_UNIX_OFFSET)?;
    if unix < 365 * 86_400 {
        return None;
    }
    let ticks = unix.checked_add(11_644_473_600)?.checked_mul(10_000_000)?;
    local_time(ticks)
}

fn ebml_field<R: Read + Seek>(r: &mut R, at: &mut u64, end: u64, id: bool) -> Option<(u64, bool)> {
    let mut bytes = [0u8; 8];
    if *at >= end {
        return None;
    }
    read_at(r, *at, &mut bytes[..1])?;
    let width = bytes[0].leading_zeros() as usize + 1;
    if width > if id { 4 } else { 8 } || width as u64 > end - *at {
        return None;
    }
    if width > 1 {
        read_at(r, *at + 1, &mut bytes[1..width])?;
    }
    *at += width as u64;
    let marker = 0x80 >> (width - 1);
    let unknown = !id
        && bytes[0] & (marker - 1) == marker - 1
        && bytes[1..width].iter().all(|&byte| byte == 0xff);
    if !id {
        bytes[0] &= marker - 1;
    }
    let value = bytes[..width]
        .iter()
        .fold(0u64, |value, byte| (value << 8) | u64::from(*byte));
    Some((value, unknown))
}

fn ebml_element<R: Read + Seek>(
    r: &mut R,
    mut at: u64,
    end: u64,
    wanted: u64,
) -> Option<(u64, u64)> {
    const SEGMENT: u64 = 0x1853_8067;
    for _ in 0..MAX_STEPS {
        let (id, _) = ebml_field(r, &mut at, end, true)?;
        let (size, unknown) = ebml_field(r, &mut at, end, false)?;
        let stop = if unknown && id == SEGMENT {
            end
        } else if unknown {
            return None;
        } else {
            at.checked_add(size).filter(|stop| *stop <= end)?
        };
        if id == wanted {
            return Some((at, stop));
        }
        at = stop;
    }
    None
}

fn matroska_ticks<R: Read + Seek>(r: &mut R) -> Option<u64> {
    let end = r.seek(SeekFrom::End(0)).ok()?;
    let mut signature = [0; 4];
    read_at(r, 0, &mut signature)?;
    if signature != [0x1a, 0x45, 0xdf, 0xa3] {
        return None;
    }
    let (start, end) = ebml_element(r, 0, end, 0x1853_8067)?;
    let (start, end) = ebml_element(r, start, end, 0x1549_a966)?;
    let (start, end) = ebml_element(r, start, end, 0x4461)?;
    if end - start != 8 {
        return None;
    }
    let mut date = [0; 8];
    read_at(r, start, &mut date)?;
    // DateUTC is signed nanoseconds since 2001-01-01T00:00:00Z.
    const MATROSKA_EPOCH_TICKS: u64 = 126_227_808_000_000_000;
    MATROSKA_EPOCH_TICKS.checked_add_signed(i64::from_be_bytes(date).div_euclid(100))
}

fn riff_chunk<R: Read + Seek>(
    r: &mut R,
    mut at: u64,
    end: u64,
    tag: &[u8; 4],
    list: Option<&[u8; 4]>,
) -> Option<(u64, u64)> {
    for _ in 0..MAX_STEPS {
        if at.checked_add(8)? > end {
            return None;
        }
        let mut header = [0; 8];
        read_at(r, at, &mut header)?;
        let len = u64::from(u32::from_le_bytes(header[4..].try_into().ok()?));
        let start = at + 8;
        let stop = start.checked_add(len).filter(|stop| *stop <= end)?;
        if &header[..4] == tag {
            if let Some(list) = list {
                let mut kind = [0; 4];
                if len >= 4 {
                    read_at(r, start, &mut kind)?;
                    if &kind == list {
                        return Some((start + 4, stop));
                    }
                }
            } else {
                return Some((start, stop));
            }
        }
        at = stop.checked_add(len & 1)?;
    }
    None
}

fn avi<R: Read + Seek>(r: &mut R) -> Option<CaptureTime> {
    let end = r.seek(SeekFrom::End(0)).ok()?;
    let (start, end) = riff_chunk(r, 0, end, b"RIFF", Some(b"AVI "))?;
    let date = [b"hdrl", b"INFO"].iter().find_map(|list| {
        let (start, end) = riff_chunk(r, start, end, b"LIST", Some(list))?;
        let (start, end) = riff_chunk(r, start, end, b"IDIT", None)?;
        (end - start <= 64)
            .then(|| read_block(r, start, end - start))
            .flatten()
    })?;
    let text = std::str::from_utf8(&date)
        .ok()?
        .trim_end_matches(['\0', '\r', '\n', ' ']);
    // AVI IDIT uses the asctime layout, including space-padded single digit days.
    let parts: Vec<_> = text.split_ascii_whitespace().collect();
    let [_, month, day, time, year] = parts.as_slice() else {
        return None;
    };
    let month = [
        "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
    ]
    .iter()
    .position(|name| name.eq_ignore_ascii_case(month))?;
    let date = CaptureDate::new(year.parse().ok()?, month as u32 + 1, day.parse().ok()?)?;
    let (hour, rest) = time.split_once(':')?;
    let (minute, second) = rest.split_once(':')?;
    let time = clock(
        hour.parse().ok()?,
        minute.parse().ok()?,
        second.parse().ok()?,
    );
    Some(CaptureTime { date, time })
}

fn asf_ticks<R: Read + Seek>(r: &mut R) -> Option<u64> {
    const HEADER: [u8; 16] = *b"\x30\x26\xb2\x75\x8e\x66\xcf\x11\xa6\xd9\x00\xaa\x00\x62\xce\x6c";
    const FILE_PROPERTIES: [u8; 16] =
        *b"\xa1\xdc\xab\x8c\x47\xa9\xcf\x11\x8e\xe4\x00\xc0\x0c\x20\x53\x65";
    let end = r.seek(SeekFrom::End(0)).ok()?;
    let mut header = [0; 30];
    read_at(r, 0, &mut header)?;
    if header[..16] != HEADER {
        return None;
    }
    let end = u64::from_le_bytes(header[16..24].try_into().ok()?).min(end);
    let count = u32::from_le_bytes(header[24..28].try_into().ok()?);
    let mut at = 30u64;
    for _ in 0..count.min(MAX_STEPS as u32) {
        if at.checked_add(24)? > end {
            return None;
        }
        let mut object = [0; 24];
        read_at(r, at, &mut object)?;
        let len = u64::from_le_bytes(object[16..].try_into().ok()?);
        let stop = at.checked_add(len).filter(|stop| *stop <= end)?;
        if len < 24 {
            return None;
        }
        if object[..16] == FILE_PROPERTIES && len >= 56 {
            let mut ticks = [0; 8];
            read_at(r, at + 48, &mut ticks)?;
            return Some(u64::from_le_bytes(ticks));
        }
        at = stop;
    }
    None
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    fn utc_time(ticks: u64) -> Option<CaptureTime> {
        let seconds = ticks as i64 / 10_000_000 - 11_644_473_600;
        let (year, month, day) = cleanup_core::time::civil_from_days(seconds.div_euclid(86_400));
        let clock = seconds.rem_euclid(86_400) as u32;
        Some(CaptureTime {
            date: CaptureDate::new(year, month, day)?,
            time: Some((clock / 3600, clock / 60 % 60, clock % 60)),
        })
    }

    fn date(bytes: &[u8], extension: &str) -> Option<CaptureDate> {
        capture_time(&mut Cursor::new(bytes), extension, utc_time).map(|taken| taken.date)
    }

    fn put16(out: &mut Vec<u8>, big: bool, value: u16) {
        out.extend(if big {
            value.to_be_bytes()
        } else {
            value.to_le_bytes()
        });
    }

    fn put32(out: &mut Vec<u8>, big: bool, value: u32) {
        out.extend(if big {
            value.to_be_bytes()
        } else {
            value.to_le_bytes()
        });
    }

    /// A TIFF header, an IFD0 that points at an EXIF IFD, and one date tag.
    pub(crate) fn exif(big: bool, tag: u16, when: &str) -> Vec<u8> {
        let mut out = if big {
            b"MM\0*".to_vec()
        } else {
            b"II*\0".to_vec()
        };
        put32(&mut out, big, 8);
        for (entry_tag, kind, count, value) in [(EXIF_IFD_POINTER, 4, 1, 26), (tag, ASCII, 20, 44)]
        {
            put16(&mut out, big, 1);
            put16(&mut out, big, entry_tag);
            put16(&mut out, big, kind);
            put32(&mut out, big, count);
            put32(&mut out, big, value);
            put32(&mut out, big, 0);
        }
        out.extend(when.as_bytes());
        out.push(0);
        out
    }

    pub(crate) fn jpeg_with(tiff: &[u8]) -> Vec<u8> {
        let mut out = vec![0xFF, 0xD8, 0xFF, 0xE0, 0, 16];
        out.extend(b"JFIF\0\x01\x01\0\0\x01\0\x01\0\0");
        out.extend([0xFF, 0xE1]);
        out.extend(((tiff.len() + 8) as u16).to_be_bytes());
        out.extend(b"Exif\0\0");
        out.extend(tiff);
        out.extend([0xFF, 0xDA, 0, 2, 1, 2, 3, 0xFF, 0xD9]);
        out
    }

    fn iso_box(kind: &[u8; 4], content: &[u8]) -> Vec<u8> {
        let mut out = ((content.len() + 8) as u32).to_be_bytes().to_vec();
        out.extend(kind);
        out.extend(content);
        out
    }

    fn heif_with(tiff: &[u8]) -> Vec<u8> {
        let ftyp = iso_box(b"ftyp", b"heic\0\0\0\0mif1heic");
        let meta = |exif_offset: u32| {
            let infe = |id: u16, kind: &[u8; 4]| {
                let mut c = vec![2, 0, 0, 0];
                c.extend(id.to_be_bytes());
                c.extend([0, 0]);
                c.extend(kind);
                c.push(0);
                iso_box(b"infe", &c)
            };
            let mut iinf = vec![0, 0, 0, 0, 0, 2];
            iinf.extend(infe(1, b"hvc1"));
            iinf.extend(infe(2, b"Exif"));
            // Version 1, 4-byte offsets and lengths, no base offset or index.
            let mut iloc = vec![1, 0, 0, 0, 0x44, 0x00, 0, 2];
            for (id, offset, length) in
                [(1u16, 0u32, 1u32), (2, exif_offset, tiff.len() as u32 + 10)]
            {
                iloc.extend(id.to_be_bytes());
                iloc.extend([0, 0, 0, 0, 0, 1]);
                iloc.extend(offset.to_be_bytes());
                iloc.extend(length.to_be_bytes());
            }
            let mut content = vec![0, 0, 0, 0];
            content.extend(iso_box(b"hdlr", &[0; 24]));
            content.extend(iso_box(b"iinf", &iinf));
            content.extend(iso_box(b"iloc", &iloc));
            iso_box(b"meta", &content)
        };
        let exif_offset = (ftyp.len() + meta(0).len() + 8) as u32;
        let mut payload = 6u32.to_be_bytes().to_vec();
        payload.extend(b"Exif\0\0");
        payload.extend(tiff);
        [ftyp, meta(exif_offset), iso_box(b"mdat", &payload)].concat()
    }

    fn png_with(tiff: &[u8]) -> Vec<u8> {
        let chunk = |kind: &[u8; 4], data: &[u8]| {
            let mut out = (data.len() as u32).to_be_bytes().to_vec();
            out.extend(kind);
            out.extend(data);
            out.extend([0; 4]);
            out
        };
        [
            b"\x89PNG\r\n\x1a\n".to_vec(),
            chunk(b"IHDR", &[0; 13]),
            chunk(b"eXIf", tiff),
            chunk(b"IEND", &[]),
        ]
        .concat()
    }

    fn webp_with(tiff: &[u8]) -> Vec<u8> {
        let mut body = b"WEBPVP8 ".to_vec();
        body.extend(3u32.to_le_bytes());
        body.extend([1, 2, 3, 0]);
        body.extend(b"EXIF");
        body.extend((tiff.len() as u32).to_le_bytes());
        body.extend(tiff);
        if tiff.len() % 2 == 1 {
            body.push(0);
        }
        let mut out = b"RIFF".to_vec();
        out.extend((body.len() as u32).to_le_bytes());
        out.extend(body);
        out
    }

    /// An MP4 whose movie header follows the media data, as most cameras write it.
    pub(crate) fn mp4_with(unix_seconds: u64, version: u8) -> Vec<u8> {
        let seconds = unix_seconds + QUICKTIME_UNIX_OFFSET;
        let mut mvhd = vec![version, 0, 0, 0];
        if version == 1 {
            mvhd.extend(seconds.to_be_bytes());
            mvhd.extend(seconds.to_be_bytes());
        } else {
            mvhd.extend((seconds as u32).to_be_bytes());
            mvhd.extend((seconds as u32).to_be_bytes());
        }
        mvhd.extend([0; 80]);
        [
            iso_box(b"ftyp", b"isom\0\0\x02\0isomiso2mp41"),
            iso_box(b"mdat", &[0; 64]),
            iso_box(b"moov", &iso_box(b"mvhd", &mvhd)),
        ]
        .concat()
    }

    fn expected(year: i64, month: u32, day: u32) -> Option<CaptureDate> {
        Some(CaptureDate { year, month, day })
    }

    #[test]
    fn exif_dates_are_read_from_every_photo_container() {
        for big in [false, true] {
            let tiff = exif(big, DATE_TIME_ORIGINAL, "2019:07:15 10:30:00");
            assert_eq!(date(&tiff, "dng"), expected(2019, 7, 15), "big={big}");
            assert_eq!(
                date(&jpeg_with(&tiff), "jpg"),
                expected(2019, 7, 15),
                "big={big}"
            );
            assert_eq!(
                date(&heif_with(&tiff), "heic"),
                expected(2019, 7, 15),
                "big={big}"
            );
            assert_eq!(
                date(&png_with(&tiff), "png"),
                expected(2019, 7, 15),
                "big={big}"
            );
            assert_eq!(
                date(&webp_with(&tiff), "webp"),
                expected(2019, 7, 15),
                "big={big}"
            );
        }
    }

    #[test]
    fn digitized_date_is_used_when_the_original_is_missing() {
        let tiff = exif(false, DATE_TIME_DIGITIZED, "2008:02:29 23:59:59");
        assert_eq!(date(&jpeg_with(&tiff), "jpeg"), expected(2008, 2, 29));
    }

    #[test]
    fn unset_and_impossible_camera_dates_are_rejected() {
        for bad in [
            "0000:00:00 00:00:00",
            "                   ",
            "2019:13:01 00:00:00",
            "2019:02:29 00:00:00",
            "2019-07-15 10:30:00",
            "1850:01:01 00:00:00",
        ] {
            let tiff = exif(false, DATE_TIME_ORIGINAL, bad);
            assert_eq!(date(&jpeg_with(&tiff), "jpg"), None, "{bad:?}");
        }
        // The edit date in IFD0 is not a capture date.
        let tiff = exif(false, 0x0132, "2019:07:15 10:30:00");
        assert_eq!(date(&tiff, "tif"), None);
    }

    #[test]
    fn movie_headers_give_the_recording_date() {
        // 2019-07-15T12:00:00Z
        let noon = 1_563_192_000;
        assert_eq!(date(&mp4_with(noon, 0), "mp4"), expected(2019, 7, 15));
        assert_eq!(date(&mp4_with(noon, 1), "mov"), expected(2019, 7, 15));
        // Unset creation times: the QuickTime epoch and Unix time zero.
        let mut unset = mp4_with(0, 0);
        assert_eq!(date(&unset, "mp4"), None);
        let at = unset.windows(4).position(|w| w == b"mvhd").unwrap() + 8;
        unset[at..at + 4].copy_from_slice(&[0; 4]);
        assert_eq!(date(&unset, "mp4"), None);
    }

    #[test]
    fn filename_dates_cover_phone_exports_and_screenshots() {
        for (stem, time) in [
            ("IMG_20231014_132205", Some((13, 22, 5))),
            ("VID_20231014_132205", Some((13, 22, 5))),
            ("PXL_20231014_132205123", Some((13, 22, 5))),
            ("20231014_132205", Some((13, 22, 5))),
            ("IMG-20231014-WA0001", None),
            ("Screenshot 2023-10-14 132205", Some((13, 22, 5))),
            ("Screenshot_20231014-132205", Some((13, 22, 5))),
            ("Screenshot 2023-10-14 at 13.22.05", Some((13, 22, 5))),
            ("signal-2023-10-14-132205", Some((13, 22, 5))),
            ("PHOTO-2023-10-14-13-22-05", Some((13, 22, 5))),
            ("旅行-2023-10-14", None),
            ("IMG_20231014_252205", None),
        ] {
            let parsed = filename_time(stem, 2027).unwrap();
            assert_eq!(Some(parsed.date), expected(2023, 10, 14), "{stem}");
            assert_eq!(parsed.time, time, "{stem}");
        }
        for stem in [
            "IMG_20231014132205",
            "120231014",
            "IMG_20230229",
            "IMG_2028-01-01",
        ] {
            assert_eq!(filename_time(stem, 2027), None, "{stem}");
        }
    }

    fn additional_formats() -> Vec<(&'static str, Vec<u8>)> {
        let tiff = exif(false, DATE_TIME_ORIGINAL, "2019:07:15 12:00:00");
        let mut orf = tiff.clone();
        orf[..4].copy_from_slice(b"IIRO");
        let mut rw2 = tiff.clone();
        rw2[..4].copy_from_slice(b"IIU\0");
        let mut cmt2 = b"II*\0\x08\0\0\0".to_vec();
        cmt2.extend(&tiff[26..]);
        cmt2[18..22].copy_from_slice(&26u32.to_le_bytes());
        let mut canon =
            b"\x85\xc0\xb6\x87\x82\x0f\x11\xe0\x81\x11\xf4\xce\x46\x2b\x6a\x48".to_vec();
        canon.extend(iso_box(b"CMT2", &cmt2));
        let cr3 = iso_box(b"moov", &iso_box(b"uuid", &canon));
        let jpeg = jpeg_with(&tiff);
        let mut raf = vec![0; 92];
        raf[..16].copy_from_slice(b"FUJIFILMCCD-RAW ");
        raf[84..88].copy_from_slice(&92u32.to_be_bytes());
        raf[88..92].copy_from_slice(&(jpeg.len() as u32).to_be_bytes());
        raf.extend(jpeg);

        let unix = 1_563_192_000i64;
        let mut mkv =
            b"\x1a\x45\xdf\xa3\x80\x18\x53\x80\x67\xff\x15\x49\xa9\x66\x8b\x44\x61\x88".to_vec();
        mkv.extend(((unix - 978_307_200) * 1_000_000_000).to_be_bytes());
        let riff = |kind: &[u8; 4], data: &[u8]| {
            let mut chunk = kind.to_vec();
            chunk.extend((data.len() as u32).to_le_bytes());
            chunk.extend(data);
            if data.len() % 2 != 0 {
                chunk.push(0);
            }
            chunk
        };
        let idit = riff(b"IDIT", b"Mon Jul 15 12:00:00 2019\n\0");
        let hdr = riff(b"LIST", &[b"hdrl".as_slice(), &idit].concat());
        let avi = riff(b"RIFF", &[b"AVI ".as_slice(), &hdr].concat());
        let mut wmv = vec![0; 134];
        wmv[..16]
            .copy_from_slice(b"\x30\x26\xb2\x75\x8e\x66\xcf\x11\xa6\xd9\x00\xaa\x00\x62\xce\x6c");
        wmv[16..24].copy_from_slice(&134u64.to_le_bytes());
        wmv[24..28].copy_from_slice(&1u32.to_le_bytes());
        wmv[30..46]
            .copy_from_slice(b"\xa1\xdc\xab\x8c\x47\xa9\xcf\x11\x8e\xe4\x00\xc0\x0c\x20\x53\x65");
        wmv[46..54].copy_from_slice(&104u64.to_le_bytes());
        wmv[78..86].copy_from_slice(&((unix as u64 + 11_644_473_600) * 10_000_000).to_le_bytes());
        vec![
            ("orf", orf),
            ("rw2", rw2),
            ("pef", tiff),
            ("cr3", cr3),
            ("raf", raf),
            ("mkv", mkv.clone()),
            ("webm", mkv),
            ("avi", avi),
            ("wmv", wmv),
        ]
    }

    #[test]
    fn additional_photo_and_video_containers_retain_capture_time() {
        for (ext, bytes) in additional_formats() {
            assert!(MediaKind::PhotosAndVideos.includes(ext));
            let capture = capture_time(&mut Cursor::new(bytes), ext, utc_time)
                .unwrap_or_else(|| panic!("{ext}"));
            assert_eq!(
                capture.iso().as_deref(),
                Some("2019-07-15T12:00:00"),
                "{ext}"
            );
        }
        assert!(MediaKind::Videos.includes("mts") && MediaKind::Videos.includes("m2ts"));
        assert!(MediaKind::Photos.includes("srw") && MediaKind::Photos.includes("nrw"));
    }

    #[test]
    fn other_types_and_mismatched_contents_have_no_capture_date() {
        let tiff = exif(false, DATE_TIME_ORIGINAL, "2019:07:15 10:30:00");
        assert_eq!(date(&jpeg_with(&tiff), "mkv"), None);
        assert_eq!(date(&jpeg_with(&tiff), "png"), None);
        assert_eq!(date(b"plain text", "jpg"), None);
        assert_eq!(date(&[], "mp4"), None);
        assert!(MediaKind::Photos.includes("heic") && MediaKind::Photos.includes("jpg"));
        assert!(!MediaKind::Photos.includes("svg") && !MediaKind::Photos.includes("mp4"));
        assert!(MediaKind::Videos.includes("mov") && !MediaKind::Videos.includes("png"));
    }

    #[test]
    fn damaged_files_never_panic() {
        let tiff = exif(true, DATE_TIME_ORIGINAL, "2019:07:15 10:30:00");
        let mut samples = vec![
            ("jpg", jpeg_with(&tiff)),
            ("tif", tiff.clone()),
            ("heic", heif_with(&tiff)),
            ("png", png_with(&tiff)),
            ("webp", webp_with(&tiff)),
            ("mp4", mp4_with(1_563_192_000, 1)),
        ];
        samples.extend(additional_formats());
        let mut seed = 0x2545_F491_4F6C_DD1Du64;
        for (extension, sample) in &samples {
            for len in 0..sample.len() {
                date(&sample[..len], extension);
            }
            for _ in 0..2_000 {
                let mut damaged = sample.clone();
                for _ in 0..4 {
                    seed ^= seed << 13;
                    seed ^= seed >> 7;
                    seed ^= seed << 17;
                    let at = (seed as usize) % damaged.len();
                    damaged[at] = (seed >> 32) as u8;
                }
                date(&damaged, extension);
            }
        }
    }
}
