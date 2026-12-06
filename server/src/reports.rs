//! XLSX 2-sheet report generation via temp disk file with RAII cleanup and formula protection.

use std::borrow::Cow;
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

pub fn sanitize_excel_text(raw: &str) -> Cow<'_, str> {
    let trimmed = raw.trim_start();
    if raw.starts_with(['=', '+', '-', '@', '\t', '\r', '\n'])
        || trimmed.starts_with(['=', '+', '-', '@'])
    {
        Cow::Owned(format!("'{raw}"))
    } else {
        Cow::Borrowed(raw)
    }
}

fn sanitize_sheet_name(raw: &str, fallback: &str) -> String {
    let stripped: String = raw
        .trim()
        .chars()
        .filter(|c| !matches!(c, ':' | '\\' | '/' | '?' | '*' | '[' | ']') && !c.is_control())
        .collect();
    let trimmed = stripped.trim_matches('\'').trim();
    let mut out = String::new();
    let mut utf16_len = 0usize;
    for ch in trimmed.chars() {
        let len = ch.len_utf16();
        if utf16_len + len > 31 {
            break;
        }
        out.push(ch);
        utf16_len += len;
    }
    let clean = out.trim_matches('\'').trim();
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
    mode: ExportMode,
    include_network_zone: bool,
) -> Result<TempXlsxFile, AppError> {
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
    if details_name == summary_name {
        details_name = "OrderDetails".to_string();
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

    let show_row_zone = include_network_zone && matches!(mode, ExportMode::FilteredOrders);
    let mut detail_headers = vec![
        &labels.col_order_code,
        &labels.col_customer,
        &labels.col_coordinator,
        &labels.col_operator,
        &labels.col_printer,
        &labels.col_material,
        &labels.col_post_processes,
        &labels.col_width_mm,
        &labels.col_height_mm,
        &labels.col_quantity,
        &labels.col_area_m2,
        &labels.col_file_version,
        &labels.col_received_date,
        &labels.col_expected_delivery,
        &labels.col_completed_at,
        &labels.col_notes,
    ];
    if show_row_zone {
        detail_headers.push(&labels.col_network_zone);
    }
    for (col, title) in detail_headers.iter().enumerate() {
        ws_details
            .write_string_with_format(
                0,
                col as u16,
                sanitize_excel_text(title).as_ref(),
                &header_fmt,
            )
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
    }

    for (idx, r) in rows.iter().enumerate() {
        let row_idx = (idx + 1) as u32;
        ws_details
            .write_string(row_idx, 0, sanitize_excel_text(&r.order_code).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 1, sanitize_excel_text(&r.customer_name).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(
                row_idx,
                2,
                sanitize_excel_text(&r.assignee_display_name).as_ref(),
            )
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(
                row_idx,
                3,
                sanitize_excel_text(&r.performer_display_name).as_ref(),
            )
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 4, sanitize_excel_text(&r.printer_name).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 5, sanitize_excel_text(&r.material_name).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(
                row_idx,
                6,
                sanitize_excel_text(&r.post_process_names).as_ref(),
            )
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_number(row_idx, 7, r.width_mm as f64)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_number(row_idx, 8, r.height_mm as f64)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_number(row_idx, 9, r.quantity as f64)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_number_with_format(row_idx, 10, r.area_mm2 as f64 / 1_000_000.0, &area_fmt)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 11, format!("V{}", r.file_version))
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 12, sanitize_excel_text(&r.received_date).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        let expected_str = r
            .expected_delivery_at
            .map(|ts| format_vn_datetime(ts.saturating_mul(1000)))
            .unwrap_or_default();
        ws_details
            .write_string(row_idx, 13, expected_str)
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 14, format_vn_datetime(r.done_at))
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        ws_details
            .write_string(row_idx, 15, sanitize_excel_text(&r.notes).as_ref())
            .map_err(|e| AppError::internal(format!("xlsx write error: {e}")))?;
        if show_row_zone {
            let zone_label = r.last_network_zone.map(|z| z.display_vi()).unwrap_or("—");
            ws_details
                .write_string(row_idx, 16, zone_label)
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
