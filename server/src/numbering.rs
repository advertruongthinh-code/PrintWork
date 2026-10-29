//! Order numbering: `PW-YYYY-NNNNNN`, one sequence per year, never reused.
//!
//! The sequence lives in `order_number_counters` and is allocated inside the
//! caller's `BEGIN IMMEDIATE` transaction. The display code is a plain TEXT
//! column so a later format change is an UPDATE, not a table rebuild.

use std::time::{SystemTime, UNIX_EPOCH};

use rusqlite::{OptionalExtension, Transaction};

/// Vietnam has no daylight saving time, so a fixed offset is enough.
pub const VN_OFFSET_MS: i64 = 7 * 60 * 60 * 1000;
/// Ninth digit is the hard ceiling; beyond it the format stops being sorted.
pub const MAX_SEQ: i64 = 999_999_999;

#[derive(Debug, thiserror::Error)]
pub enum NumberingError {
    #[error("sqlite error: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("order number space for the year is exhausted")]
    Exhausted,
}

/// Injectable clock so the New Year boundary can be tested without waiting.
pub trait Clock {
    fn now_ms(&self) -> i64;
}

pub struct SystemClock;

impl Clock for SystemClock {
    fn now_ms(&self) -> i64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|elapsed| elapsed.as_millis() as i64)
            .unwrap_or_default()
    }
}

/// The calendar year of an instant in Vietnam time.
pub fn year_at(now_ms: i64) -> i64 {
    let days = (now_ms + VN_OFFSET_MS).div_euclid(86_400_000);
    civil_year_from_days(days)
}

/// `PW-` plus four digit year plus at least six digits of sequence. The width
/// grows by itself past 999 999 because `{:06}` is a minimum, not a maximum.
pub fn format_code(year: i64, seq: i64) -> String {
    format!("PW-{year:04}-{seq:06}")
}

/// Allocate the next sequence for the year. Must run inside the same
/// transaction as the order insert; the caller owns `BEGIN IMMEDIATE`.
pub fn allocate(tx: &Transaction<'_>, year: i64) -> Result<i64, NumberingError> {
    let seq: Option<i64> = tx
        .query_row(
            "INSERT INTO order_number_counters (order_year, last_seq) VALUES (?1, 1)
             ON CONFLICT (order_year) DO UPDATE SET last_seq = last_seq + 1
                 WHERE order_number_counters.last_seq < ?2
             RETURNING last_seq",
            rusqlite::params![year, MAX_SEQ],
            |row| row.get(0),
        )
        .optional()?;
    seq.ok_or(NumberingError::Exhausted)
}

/// Uppercase, drop whitespace, and make sure the string starts with `PW-`.
/// Returns `None` for an empty query so callers can return the latest page.
pub fn normalize_query(raw: &str) -> Option<String> {
    let compact: String = raw
        .chars()
        .filter(|character| !character.is_whitespace())
        .collect::<String>()
        .to_uppercase();
    if compact.is_empty() {
        return None;
    }
    if let Some(rest) = compact.strip_prefix("PW") {
        let rest = rest.strip_prefix('-').unwrap_or(rest);
        if rest.is_empty() {
            return None;
        }
        Some(format!("PW-{rest}"))
    } else {
        Some(format!("PW-{compact}"))
    }
}

/// Smallest string strictly greater than every string with this prefix.
/// `None` means the prefix cannot be bounded and the caller should not add an
/// upper bound.
pub fn prefix_upper(prefix: &str) -> Option<String> {
    let mut buffer = prefix.as_bytes().to_vec();
    while let Some(last) = buffer.pop() {
        if last < 0x7f {
            buffer.push(last + 1);
            return String::from_utf8(buffer).ok();
        }
    }
    None
}

/// Howard Hinnant's civil-from-days, days counted from 1970-01-01.
fn civil_year_from_days(days: i64) -> i64 {    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let day_of_era = z - era * 146_097;
    let year_of_era =
        (day_of_era - day_of_era / 1_460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let year = year_of_era + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_prime = (5 * day_of_year + 2) / 153;
    let month = if month_prime < 10 {
        month_prime + 3
    } else {
        month_prime - 9
    };
    if month <= 2 { year + 1 } else { year }
}

/// Calendar date in Vietnam time.
pub fn vn_date(now_ms: i64) -> (i64, u32, u32) {
    let days = (now_ms + VN_OFFSET_MS).div_euclid(86_400_000);
    civil_from_days(days)
}

fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let day_of_era = z - era * 146_097;
    let year_of_era =
        (day_of_era - day_of_era / 1_460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let year = year_of_era + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_prime = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * month_prime + 2) / 5 + 1;
    let month = if month_prime < 10 {
        month_prime + 3
    } else {
        month_prime - 9
    };
    let year = if month <= 2 { year + 1 } else { year };
    (year, month as u32, day as u32)
}

/// Previous calendar month as `YYYY-MM`.
pub fn previous_period(year: i64, month: u32) -> String {
    if month == 1 {
        format!("{:04}-12", year - 1)
    } else {
        format!("{year:04}-{:02}", month - 1)
    }
}

/// First and last instant of a `YYYY-MM` period in Vietnam time, as a half-open
/// range in UTC milliseconds.
pub fn vn_month_range(period: &str) -> Option<(i64, i64)> {
    let (year, month) = period.split_once('-')?;
    let year: i64 = year.parse().ok()?;
    let month: i64 = month.parse().ok()?;
    if !(1..=12).contains(&month) {
        return None;
    }
    let start_days = days_from_civil(year, month, 1);
    let (next_year, next_month) = if month == 12 {
        (year + 1, 1)
    } else {
        (year, month + 1)
    };
    let end_days = days_from_civil(next_year, next_month, 1);
    Some((
        start_days * 86_400_000 - VN_OFFSET_MS,
        end_days * 86_400_000 - VN_OFFSET_MS,
    ))
}

fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let year = if month <= 2 { year - 1 } else { year };
    let era = if year >= 0 { year } else { year - 399 } / 400;
    let year_of_era = year - era * 400;
    let month_prime = if month > 2 { month - 3 } else { month + 9 };
    let day_of_year = (153 * month_prime + 2) / 5 + day - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}

#[cfg(test)]
mod month_tests {
    use super::vn_month_range;

    #[test]
    fn a_month_starts_at_vietnam_midnight() {
        let (start, end) = vn_month_range("2026-10").expect("period");
        assert_eq!(end - start, 31 * 86_400_000);
        // 2026-10-01T00:00+07:00 == 2026-09-30T17:00Z
        // 2026-10-01T00:00+07:00 == 2026-09-30T17:00Z
        assert_eq!(start, 1_790_787_600_000);
    }

    #[test]
    fn december_rolls_into_the_next_year() {
        let (start, end) = vn_month_range("2026-12").expect("period");
        assert_eq!(end - start, 31 * 86_400_000);
    }

    #[test]
    fn a_bad_period_is_rejected() {
        assert!(vn_month_range("2026-13").is_none());
        assert!(vn_month_range("2026").is_none());
        assert!(vn_month_range("abc").is_none());
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // 2025-12-31T23:59:59+07:00 and 2026-01-01T00:00:00+07:00.
    const LAST_SECOND_2025: i64 = 1_767_200_399_000;
    const FIRST_SECOND_2026: i64 = 1_767_200_400_000;

    #[test]
    fn year_flips_at_vietnam_midnight() {
        assert_eq!(year_at(LAST_SECOND_2025), 2025);
        assert_eq!(year_at(FIRST_SECOND_2026), 2026);
    }

    #[test]
    fn code_keeps_six_digits_and_grows_past_them() {
        assert_eq!(format_code(2026, 846), "PW-2026-000846");
        assert_eq!(format_code(2026, 1), "PW-2026-000001");
        assert_eq!(format_code(2026, 1_000_000), "PW-2026-1000000");
    }

    #[test]
    fn query_normalization_accepts_lowercase_and_missing_dash() {
        assert_eq!(normalize_query("pw-202").as_deref(), Some("PW-202"));
        assert_eq!(normalize_query("PW2026").as_deref(), Some("PW-2026"));
        assert_eq!(normalize_query("  pw-2026  ").as_deref(), Some("PW-2026"));
        assert_eq!(normalize_query("   "), None);
    }

    #[test]
    fn prefix_upper_increments_the_last_byte() {
        assert_eq!(prefix_upper("PW-202").as_deref(), Some("PW-203"));
        assert_eq!(prefix_upper("PW-2029").as_deref(), Some("PW-202:"));
        assert_eq!(prefix_upper("PW-2026-00057").as_deref(), Some("PW-2026-00058"));
        assert_eq!(prefix_upper("999").as_deref(), Some("99:"));
    }
}
