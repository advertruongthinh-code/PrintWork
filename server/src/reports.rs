//! XLSX 2-sheet report generation via temp disk file with RAII cleanup and formula protection.

use std::borrow::Cow;
use std::cmp::Ordering;
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::task::{Context, Poll};

use axum::body::Body;
use axum::http::header;
use axum::response::{IntoResponse, Response};
use chrono::{TimeZone, Utc};
use futures_util::Stream;
use rust_xlsxwriter::{Format, Workbook};
use serde::Deserialize;
use tokio_util::bytes::Bytes;
use tokio_util::io::ReaderStream;
use unicode_normalization::UnicodeNormalization;
use unicode_normalization::char::is_combining_mark;

use crate::db::ExportRow;
use crate::domain::{NetworkZone, VN_OFFSET_SECS};
use crate::error::AppError;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExportMode {
    FinalizedMonthly { finalize_zone: Option<NetworkZone> },
    FilteredOrders,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(default)]
pub struct ExportLabels {
    pub sheet_summary: String,
    pub sheet_details: String,
    pub col_operator: String,
    pub col_completed_orders: String,
    pub col_total_area_m2: String,
    pub col_order_code: String,
    pub col_customer: String,
    pub col_coordinator: String,
    pub col_printer: String,
    pub col_material: String,
    pub col_post_processes: String,
    pub col_width_mm: String,
    pub col_height_mm: String,
    pub col_quantity: String,
    pub col_area_m2: String,
    pub col_file_version: String,
    pub col_received_date: String,
    pub col_expected_delivery: String,
    pub col_completed_at: String,
    pub col_notes: String,
    pub col_network_zone: String,
    pub summary_finalize_zone: String,
}

impl Default for ExportLabels {
    fn default() -> Self {
        Self {
            sheet_summary: "Summary".to_string(),
            sheet_details: "OrderDetails".to_string(),
            col_operator: "Operator".to_string(),
            col_completed_orders: "CompletedOrders".to_string(),
            col_total_area_m2: "TotalAreaM2".to_string(),
            col_order_code: "OrderCode".to_string(),
            col_customer: "Customer".to_string(),
            col_coordinator: "Coordinator".to_string(),
            col_printer: "Printer".to_string(),
            col_material: "Material".to_string(),
            col_post_processes: "PostProcesses".to_string(),
            col_width_mm: "WidthMm".to_string(),
            col_height_mm: "HeightMm".to_string(),
            col_quantity: "Quantity".to_string(),
            col_area_m2: "AreaM2".to_string(),
            col_file_version: "FileVersion".to_string(),
            col_received_date: "ReceivedDate".to_string(),
            col_expected_delivery: "ExpectedDeliveryAt".to_string(),
            col_completed_at: "CompletedAt".to_string(),
            col_notes: "Notes".to_string(),
            col_network_zone: "LastNetworkZone".to_string(),
            summary_finalize_zone: "FinalizeNetworkZone".to_string(),
        }
    }
}

/// What a client may choose for the details sheet; empty means every column, by completion time.
#[derive(Debug, Default)]
pub struct ExportLayout {
    /// Keys of `COLUMNS`, in file order.
    pub columns: Option<Vec<String>>,
    pub sort: Option<Vec<SortLevel>>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct SortLevel {
    pub key: String,
    pub dir: String,
}

enum Cell<'a> {
    Text(Cow<'a, str>),
    Number(i64),
    AreaMm2(i64),
}

fn text(raw: &str) -> Cell<'_> {
    Cell::Text(Cow::Borrowed(raw))
}

struct Column {
    key: &'static str,
    header: fn(&ExportLabels) -> &str,
    cell: fn(&ExportRow) -> Cell<'_>,
}

const fn column(
    key: &'static str,
    header: fn(&ExportLabels) -> &str,
    cell: fn(&ExportRow) -> Cell<'_>,
) -> Column {
    Column { key, header, cell }
}

/// Not for clients to choose: managers get it in the export of live orders.
const ZONE: &str = "zone";
const REQUIRED: [&str; 5] = ["code", "customer", "performer", "area", "doneAt"];

/// Every column of the details sheet in the default order; `dims` is two columns.
static COLUMNS: [Column; 17] = [
    column("code", |l| &l.col_order_code, |r| text(&r.order_code)),
    column("customer", |l| &l.col_customer, |r| text(&r.customer_name)),
    column(
        "assignee",
        |l| &l.col_coordinator,
        |r| text(&r.assignee_display_name),
    ),
    column(
        "performer",
        |l| &l.col_operator,
        |r| text(&r.performer_display_name),
    ),
    column("printer", |l| &l.col_printer, |r| text(&r.printer_name)),
    column("material", |l| &l.col_material, |r| text(&r.material_name)),
    column(
        "finishes",
        |l| &l.col_post_processes,
        |r| text(&r.post_process_names),
    ),
    column("dims", |l| &l.col_width_mm, |r| Cell::Number(r.width_mm)),
    column("dims", |l| &l.col_height_mm, |r| Cell::Number(r.height_mm)),
    column("qty", |l| &l.col_quantity, |r| Cell::Number(r.quantity)),
    column("area", |l| &l.col_area_m2, |r| Cell::AreaMm2(r.area_mm2)),
    column(
        "version",
        |l| &l.col_file_version,
        |r| Cell::Text(format!("V{}", r.file_version).into()),
    ),
    column(
        "received",
        |l| &l.col_received_date,
        |r| text(&r.received_date),
    ),
    column(
        "due",
        |l| &l.col_expected_delivery,
        |r| {
            let due = r
                .expected_delivery_at
                .map(|ts| format_vn_datetime(ts.saturating_mul(1000)));
            Cell::Text(due.unwrap_or_default().into())
        },
    ),
    column(
        "doneAt",
        |l| &l.col_completed_at,
        |r| Cell::Text(format_vn_datetime(r.done_at).into()),
    ),
    column("note", |l| &l.col_notes, |r| text(&r.notes)),
    column(
        ZONE,
        |l| &l.col_network_zone,
        |r| text(r.last_network_zone.map_or("\u{2014}", |z| z.display_vi())),
    ),
];

fn check_keys<'a>(keys: impl Iterator<Item = &'a str>) -> Result<(), AppError> {
    let mut seen = Vec::new();
    for key in keys {
        // Stops at the first repeat, so no accepted list is longer than the table.
        if key == ZONE || seen.contains(&key) || !COLUMNS.iter().any(|c| c.key == key) {
            return Err(AppError::validation("unknown or repeated column key"));
        }
        seen.push(key);
    }
    Ok(())
}

fn chosen_columns(
    keys: Option<&[String]>,
    show_row_zone: bool,
) -> Result<Vec<&'static Column>, AppError> {
    let Some(keys) = keys else {
        let shown = |c: &&Column| c.key != ZONE || show_row_zone;
        return Ok(COLUMNS.iter().filter(shown).collect());
    };
    check_keys(keys.iter().map(String::as_str))?;
    if REQUIRED.iter().any(|r| !keys.iter().any(|k| k == r)) {
        return Err(AppError::validation("a required column is missing"));
    }
    let of_key = |key| COLUMNS.iter().filter(move |c| c.key == key);
    Ok(keys.iter().flat_map(of_key).collect())
}

#[derive(PartialEq, Eq, PartialOrd, Ord)]
enum SortValue<'a> {
    Number(i64),
    /// The text itself keeps equal cells together where the collation sees no difference, then a username.
    Text(CollationKey, &'a str, &'a str),
}

/// Letters and signs, then tone marks, then case: a later part only decides when the earlier ones are equal.
type CollationKey = (Vec<u32>, Vec<u8>, Vec<bool>);

/// Everything that `Intl.Collator("vi")` puts before the digits, in its order.
const SIGNS: &str =
    "\t\n\r _-\u{2013}\u{2014},;:!?.'\"()[]{}@*/\\&#%\u{2022}`^\u{b0}+\u{d7}<=>|~$\u{20ab}";
/// Grave, hook above, tilde, acute, dot below.
const TONES: &str = "\u{300}\u{309}\u{303}\u{301}\u{323}";

/// Orders text as `Intl.Collator("vi")`, the collator of the client's tables.
// shortcut: signs outside SIGNS go between it and the digits, letters outside a-z and U+0111 after z, both by code
// point, marks foreign to Vietnamese are all one rank, and only the first 256 characters count (a long note must not
// take many times its size in memory); use a collation crate when such names must match the client.
fn collation_key(raw: &str) -> CollationKey {
    const SIGN: u32 = 0x100;
    const DIGIT: u32 = 0x20_0000;
    const LETTER: u32 = 0x20_0100;
    const FOREIGN: u32 = 0x30_0000;
    const MAX_CHARS: usize = 256;
    // Four places for each letter: a, a with breve, a with circumflex; d, d with stroke; and so on.
    let letter = |c: char| LETTER + 4 * (c as u32 - 'a' as u32);
    let (mut letters, mut tones, mut upper) = (Vec::new(), Vec::new(), Vec::new());
    // Bounded twice: one character can become 18, and a run of marks is buffered whole.
    for c in raw.chars().take(MAX_CHARS).nfkd().take(MAX_CHARS) {
        if is_combining_mark(c) {
            let place = match (c, letters.last()) {
                ('\u{306}', Some(l)) if *l == letter('a') => 1,
                ('\u{302}', Some(l)) if *l == letter('a') => 2,
                ('\u{302}', Some(l)) if *l == letter('e') || *l == letter('o') => 1,
                ('\u{31b}', Some(l)) if *l == letter('o') => 2,
                ('\u{31b}', Some(l)) if *l == letter('u') => 1,
                _ => 0,
            };
            match letters.last_mut() {
                Some(l) if place > 0 => *l += place,
                _ => tones.push(
                    TONES
                        .chars()
                        .position(|t| t == c)
                        .map_or(u8::MAX, |t| 1 + t as u8),
                ),
            }
            continue;
        }
        let low = c.to_lowercase().next().unwrap_or(c);
        // Curly quotes are variants of the straight ones.
        let (plain, variant) = match low {
            '\u{2018}' => ('\'', 1),
            '\u{2019}' => ('\'', 2),
            '\u{201c}' => ('"', 1),
            '\u{201d}' => ('"', 2),
            _ => (low, 0),
        };
        letters.push(match plain {
            '0'..='9' => DIGIT + low as u32,
            'a'..='z' => letter(low),
            '\u{111}' => letter('d') + 1,
            _ if low.is_alphanumeric() => FOREIGN + low as u32,
            _ => match SIGNS.chars().position(|s| s == plain) {
                Some(at) => at as u32,
                None => SIGN + low as u32,
            },
        });
        tones.push(variant);
        upper.push(low != c);
    }
    (letters, tones, upper)
}

/// `None` is an empty cell.
fn sort_value<'a>(row: &'a ExportRow, key: &str) -> Option<SortValue<'a>> {
    let (raw, username) = match key {
        "code" => (&row.order_code, ""),
        "customer" => (&row.customer_name, ""),
        "assignee" => (&row.assignee_display_name, ""),
        "performer" => (&row.performer_display_name, row.performer_username.as_str()),
        "printer" => (&row.printer_name, ""),
        "material" => (&row.material_name, ""),
        "finishes" => (&row.post_process_names, ""),
        "received" => (&row.received_date, ""), // YYYY-MM-DD
        "note" => (&row.notes, ""),
        // By surface, as the client's tables do.
        "dims" => {
            return Some(SortValue::Number(
                row.width_mm.saturating_mul(row.height_mm),
            ));
        }
        "qty" => return Some(SortValue::Number(row.quantity)),
        "area" => return Some(SortValue::Number(row.area_mm2)),
        "version" => return Some(SortValue::Number(row.file_version.into())),
        "due" => return row.expected_delivery_at.map(SortValue::Number),
        "doneAt" => return Some(SortValue::Number(row.done_at)),
        _ => return None,
    };
    (!raw.is_empty()).then(|| SortValue::Text(collation_key(raw), raw, username))
}

/// Stable, so rows that compare equal keep the order they came in. Empty cells are last in both
/// directions, as in the client's tables.
fn sorted_rows<'a>(
    rows: &'a [ExportRow],
    levels: &[SortLevel],
) -> Result<Vec<&'a ExportRow>, AppError> {
    check_keys(levels.iter().map(|l| l.key.as_str()))?;
    if levels.iter().any(|l| l.dir != "asc" && l.dir != "desc") {
        return Err(AppError::validation("sort dir must be asc or desc"));
    }
    let values = |row| levels.iter().map(|l| sort_value(row, &l.key)).collect();
    let mut keyed: Vec<(Vec<_>, &ExportRow)> = rows.iter().map(|r| (values(r), r)).collect();
    keyed.sort_by(|(a, _), (b, _)| {
        let by_level = levels
            .iter()
            .zip(a.iter().zip(b))
            .map(|(level, pair)| match pair {
                (Some(a), Some(b)) if level.dir == "desc" => b.cmp(a),
                (Some(a), Some(b)) => a.cmp(b),
                (a, b) => a.is_none().cmp(&b.is_none()),
            });
        by_level.fold(Ordering::Equal, Ordering::then)
    });
    Ok(keyed.into_iter().map(|(_, row)| row).collect())
}

/// Makes text safe for a cell: never a formula, and cut at the cell limit, over which the whole export fails.
pub fn sanitize_excel_text(raw: &str) -> Cow<'_, str> {
    const MAX_CELL_UTF16: usize = 32_767;
    let trimmed = raw.trim_start();
    if raw.starts_with(['=', '+', '-', '@', '\t', '\r', '\n'])
        || trimmed.starts_with(['=', '+', '-', '@'])
    {
        Cow::Owned(format!("'{}", cut_utf16(raw, MAX_CELL_UTF16 - 1)))
    } else {
        Cow::Borrowed(cut_utf16(raw, MAX_CELL_UTF16))
    }
}

/// The longest start of `raw` within `max` UTF-16 units, without splitting a character.
fn cut_utf16(raw: &str, max: usize) -> &str {
    let mut units = 0;
    let end = raw.char_indices().find(|(_, c)| {
        units += c.len_utf16();
        units > max
    });
    end.map_or(raw, |(at, _)| &raw[..at])
}

fn sanitize_sheet_name(raw: &str, fallback: &str) -> String {
    let stripped: String = raw
        .trim()
        .chars()
        .filter(|c| !matches!(c, ':' | '\\' | '/' | '?' | '*' | '[' | ']') && !c.is_control())
        .collect();
    // Quotes and spaces go together: a name that still ends in a quote fails the export.
    let edge = |c: char| c == '\'' || c.is_whitespace();
    let clean = cut_utf16(stripped.trim_matches(edge), 31).trim_matches(edge);
    if clean.is_empty() || clean.eq_ignore_ascii_case("History") {
        fallback.to_string()
    } else {
        clean.to_string()
    }
}

pub struct TempXlsxFile {
    path: Option<PathBuf>,
}

impl TempXlsxFile {
    pub fn path(&self) -> Option<&Path> {
        self.path.as_deref()
    }
}

impl Drop for TempXlsxFile {
    fn drop(&mut self) {
        if let Some(p) = self.path.take() {
            let _ = std::fs::remove_file(p);
        }
    }
}

pub fn generate_xlsx_to_temp_file(
    tmp_dir: &Path,
    rows: &[ExportRow],
    labels: &ExportLabels,
    layout: &ExportLayout,
    mode: ExportMode,
    include_network_zone: bool,
) -> Result<TempXlsxFile, AppError> {
    let show_row_zone = include_network_zone && matches!(mode, ExportMode::FilteredOrders);
    let columns = chosen_columns(layout.columns.as_deref(), show_row_zone)?;
    let sorted = sorted_rows(rows, layout.sort.as_deref().unwrap_or_default())?;

    std::fs::create_dir_all(tmp_dir)
        .map_err(|e| AppError::internal(format!("failed to create tmp dir: {e}")))?;
    let file_path = tmp_dir.join(format!("export_{}.xlsx", uuid::Uuid::new_v4().simple()));
    let guard = TempXlsxFile {
        path: Some(file_path.clone()),
    };

    let mut workbook = Workbook::new();
    let header_fmt = Format::new().set_bold();
    let area_fmt = Format::new().set_num_format("0.00");

    let summary_name = sanitize_sheet_name(&labels.sheet_summary, "Summary");
    let mut details_name = sanitize_sheet_name(&labels.sheet_details, "OrderDetails");
    // Excel and the library compare sheet names without case.
    let summary_key = summary_name.to_lowercase();
    if details_name.to_lowercase() == summary_key {
        details_name = if summary_key == "orderdetails" {
            "OrderDetails2".to_string()
        } else {
            "OrderDetails".to_string()
        };
    }

    let ws_summary = workbook.add_worksheet();
    ws_summary
        .set_name(&summary_name)
        .map_err(|e| AppError::internal(format!("xlsx summary sheet name error: {e}")))?;

    let summary_headers = [
        &labels.col_operator,
        &labels.col_completed_orders,
        &labels.col_total_area_m2,
    ];
    for (col, title) in summary_headers.iter().enumerate() {
        ws_summary
            .write_string_with_format(
                0,
                col as u16,
                sanitize_excel_text(title).as_ref(),
                &header_fmt,
            )
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
    }

    let mut by_performer: BTreeMap<(&str, &str), (u64, i64)> = BTreeMap::new();
    for r in rows {
        let key = (
            r.performer_username.as_str(),
            r.performer_display_name.as_str(),
        );
        let entry = by_performer.entry(key).or_insert((0, 0));
        entry.0 += 1;
        entry.1 = entry.1.saturating_add(r.area_mm2);
    }

    for (idx, ((_user, disp), (count, total_mm2))) in by_performer.iter().enumerate() {
        let row_idx = (idx + 1) as u32;
        ws_summary
            .write_string(row_idx, 0, sanitize_excel_text(disp).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_summary
            .write_number(row_idx, 1, *count as f64)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_summary
            .write_number_with_format(row_idx, 2, *total_mm2 as f64 / 1_000_000.0, &area_fmt)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
    }

    if include_network_zone
        && let ExportMode::FinalizedMonthly {
            finalize_zone: Some(zone),
        } = mode
    {
        let meta_row = (by_performer.len() + 2) as u32;
        ws_summary
            .write_string_with_format(
                meta_row,
                0,
                sanitize_excel_text(&labels.summary_finalize_zone).as_ref(),
                &header_fmt,
            )
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_summary
            .write_string(meta_row, 1, zone.display_vi())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
    }

    let ws_details = workbook.add_worksheet();
    ws_details
        .set_name(&details_name)
        .map_err(|e| AppError::internal(format!("xlsx details sheet name error: {e}")))?;

    for (col, column) in columns.iter().enumerate() {
        let title = sanitize_excel_text((column.header)(labels));
        ws_details
            .write_string_with_format(0, col as u16, title.as_ref(), &header_fmt)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
    }

    for (idx, r) in sorted.into_iter().enumerate() {
        let row_idx = (idx + 1) as u32;
        for (col, column) in columns.iter().enumerate() {
            let col = col as u16;
            match (column.cell)(r) {
                Cell::Text(raw) => {
                    ws_details.write_string(row_idx, col, sanitize_excel_text(&raw).as_ref())
                }
                Cell::Number(n) => ws_details.write_number(row_idx, col, n as f64),
                Cell::AreaMm2(mm2) => {
                    let m2 = mm2 as f64 / 1_000_000.0;
                    ws_details.write_number_with_format(row_idx, col, m2, &area_fmt)
                }
            }
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        }
    }

    workbook
        .save(&file_path)
        .map_err(|e| AppError::internal(format!("failed to save xlsx workbook: {e}")))?;
    Ok(guard)
}

pub async fn stream_temp_xlsx_response(
    guard: TempXlsxFile,
    download_filename: &str,
) -> Result<Response, AppError> {
    let path = guard
        .path()
        .ok_or_else(|| AppError::internal("missing temp xlsx path"))?
        .to_path_buf();
    let file = tokio::fs::File::open(&path)
        .await
        .map_err(|e| AppError::internal(format!("failed to open generated xlsx: {e}")))?;
    let stream = GuardedReaderStream {
        inner: ReaderStream::new(file),
        _guard: guard,
    };
    let safe_name = sanitize_header_filename(download_filename);
    let disp = format!("attachment; filename=\"{safe_name}\"");
    Ok((
        [
            (
                header::CONTENT_TYPE,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet".to_string(),
            ),
            (header::CONTENT_DISPOSITION, disp),
        ],
        Body::from_stream(stream),
    )
        .into_response())
}

struct GuardedReaderStream {
    inner: ReaderStream<tokio::fs::File>,
    _guard: TempXlsxFile,
}

impl Stream for GuardedReaderStream {
    type Item = Result<Bytes, std::io::Error>;

    fn poll_next(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Option<Self::Item>> {
        Pin::new(&mut self.inner).poll_next(cx)
    }
}

fn sanitize_header_filename(raw: &str) -> String {
    let cleaned: String = raw
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_'))
        .collect();
    if cleaned.is_empty() {
        "printwork-export.xlsx".to_string()
    } else {
        cleaned
    }
}

fn format_vn_datetime(epoch_ms: i64) -> String {
    let vn_secs = epoch_ms.div_euclid(1000) + VN_OFFSET_SECS;
    match Utc.timestamp_opt(vn_secs, 0).single() {
        Some(dt) => dt.format("%d/%m/%Y %I:%M %p").to_string(),
        None => String::new(),
    }
}

#[cfg(test)]
mod tests {
    use std::io::Read;

    use super::*;

    #[test]
    fn completion_time_uses_vietnam_midnight_and_noon() {
        let midnight = -VN_OFFSET_SECS * 1_000;
        assert_eq!(format_vn_datetime(midnight), "01/01/1970 12:00 AM");
        assert_eq!(
            format_vn_datetime(midnight + 12 * 60 * 60 * 1_000),
            "01/01/1970 12:00 PM"
        );
    }

    #[test]
    fn a_collation_key_is_bounded_whatever_the_text() {
        // Plain, a run of marks, and one character that decomposes into 18.
        for unit in ["a", "\u{301}", "\u{fdfa}"] {
            let key = collation_key(&unit.repeat(1_000));
            assert!(key.0.len() + key.1.len() <= 512, "{unit:?}");
            assert!(key == collation_key(&unit.repeat(256)), "{unit:?}");
        }
    }

    #[test]
    fn sanitize_excel_text_prefixes_formula_triggers() {
        assert_eq!(sanitize_excel_text("=CMD()").as_ref(), "'=CMD()");
        assert_eq!(sanitize_excel_text("+1+1").as_ref(), "'+1+1");
        assert_eq!(sanitize_excel_text("-2").as_ref(), "'-2");
        assert_eq!(sanitize_excel_text("@SUM(A1)").as_ref(), "'@SUM(A1)");
        assert_eq!(sanitize_excel_text("\tbad").as_ref(), "'\tbad");
        assert_eq!(sanitize_excel_text("\nbad").as_ref(), "'\nbad");
        assert_eq!(sanitize_excel_text("   =EVIL()").as_ref(), "'   =EVIL()");
        assert_eq!(
            sanitize_sheet_name("'Sheet:1/History*", "Summary"),
            "Sheet1History"
        );
        assert_eq!(sanitize_sheet_name("History", "Summary"), "Summary");
        assert_eq!(
            sanitize_excel_text("Normal Customer").as_ref(),
            "Normal Customer"
        );
    }

    #[test]
    fn any_sheet_labels_give_two_valid_different_names() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let x = "x".repeat(29);
        let cut = format!("{x}' yy");
        for (summary, details, expected) in [
            ("A", "a", ["A", "OrderDetails"]),
            ("\u{110}ON", "\u{111}on", ["\u{110}ON", "OrderDetails"]),
            (
                "OrderDetails",
                "OrderDetails",
                ["OrderDetails", "OrderDetails2"],
            ),
            ("orderdetails", "", ["orderdetails", "OrderDetails2"]),
            (&cut, "' 'b' '", [&x, "b"]),
        ] {
            let labels = ExportLabels {
                sheet_summary: summary.to_string(),
                sheet_details: details.to_string(),
                ..ExportLabels::default()
            };
            let file = match generate_xlsx_to_temp_file(
                dir.path(),
                &[],
                &labels,
                &ExportLayout::default(),
                ExportMode::FilteredOrders,
                false,
            ) {
                Ok(file) => file,
                Err(e) => panic!("{summary:?}/{details:?}: {e:?}"),
            };
            let mut workbook = String::new();
            let read = file
                .path()
                .and_then(|p| std::fs::File::open(p).ok())
                .and_then(|f| zip::ZipArchive::new(f).ok())
                .and_then(|mut zip| {
                    zip.by_name("xl/workbook.xml")
                        .ok()?
                        .read_to_string(&mut workbook)
                        .ok()
                });
            assert!(read.is_some(), "{summary:?}/{details:?}");
            let names: Vec<&str> = workbook
                .split("<sheet name=\"")
                .skip(1)
                .filter_map(|rest| rest.split('"').next())
                .collect();
            assert_eq!(names, expected, "{summary:?}/{details:?}");
        }
    }

    #[test]
    fn generate_xlsx_writes_two_sheets_and_cleans_up_on_drop() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let rows = vec![ExportRow {
            order_code: "PW-2026-000001".to_string(),
            customer_name: "=HYPERLINK(\"http://evil\")".to_string(),
            assignee_display_name: "Coord".to_string(),
            performer_username: "in01".to_string(),
            performer_display_name: "In 01".to_string(),
            printer_name: "Taimes".to_string(),
            material_name: "Hiflex".to_string(),
            post_process_names: "Can mang".to_string(),
            width_mm: 2000,
            height_mm: 3000,
            quantity: 2,
            area_mm2: 12_000_000,
            file_version: 1,
            received_date: "2026-11-22".to_string(),
            expected_delivery_at: Some(1_795_300_000),
            done_at: 1_795_300_000_000,
            notes: "ok".to_string(),
            last_network_zone: Some(NetworkZone::OfficeLan),
        }];

        let saved_path;
        {
            let Ok(temp) = generate_xlsx_to_temp_file(
                dir.path(),
                &rows,
                &ExportLabels::default(),
                &ExportLayout::default(),
                ExportMode::FilteredOrders,
                true,
            ) else {
                panic!("xlsx generation failed");
            };
            let Some(p) = temp.path() else {
                panic!("missing path");
            };
            saved_path = p.to_path_buf();
            assert!(saved_path.is_file());

            let Ok(f) = std::fs::File::open(&saved_path) else {
                panic!("open xlsx failed");
            };
            let Ok(mut zip) = zip::ZipArchive::new(f) else {
                panic!("zip open failed");
            };
            let mut sheet2 = String::new();
            {
                let Ok(mut s2) = zip.by_name("xl/worksheets/sheet2.xml") else {
                    panic!("missing sheet2.xml");
                };
                assert!(s2.read_to_string(&mut sheet2).is_ok());
            }
            let has_sanitized = sheet2.contains("'=HYPERLINK")
                || zip
                    .by_name("xl/sharedStrings.xml")
                    .ok()
                    .map(|mut ss| {
                        let mut buf = String::new();
                        let _ = ss.read_to_string(&mut buf);
                        buf.contains("'=HYPERLINK")
                    })
                    .unwrap_or(false);
            assert!(has_sanitized);
        }
        assert!(!saved_path.exists());
    }
}
