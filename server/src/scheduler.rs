//! Monthly report schedule: once the configured day is reached, finalize the
//! previous month for any period that has no report yet. The loop runs hourly
//! so a restart after downtime still catches up.

use std::sync::Arc;
use std::time::Duration;

use crate::auth::CurrentUser;
use crate::config::Role;
use crate::db;
use crate::http::AppState;
use crate::numbering;
use crate::reports;

pub fn spawn(state: Arc<AppState>, day_of_month: u32) {
    tokio::spawn(async move {
        loop {
            tick(&state, day_of_month);
            tokio::time::sleep(Duration::from_secs(3_600)).await;
        }
    });
}

fn tick(state: &Arc<AppState>, day_of_month: u32) {
    let now = db::now_ms();
    let (year, month, day) = numbering::vn_date(now);
    if day < day_of_month {
        return;
    }
    let period = numbering::previous_period(year, month);

    let Ok(mut conn) = state.db.lock() else {
        return;
    };
    let exists: bool = conn
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM reports WHERE period = ?1)",
            [&period],
            |row| row.get(0),
        )
        .unwrap_or(true);
    if exists {
        return;
    }
    let system = CurrentUser {
        username: "system".to_string(),
        role: Role::Manager,
    };
    let _ = reports::finalize(&mut conn, &system, &period, now);
}

#[cfg(test)]
mod tests {
    use crate::numbering::previous_period;

    #[test]
    fn the_previous_period_crosses_the_year_boundary() {
        assert_eq!(previous_period(2026, 10), "2026-09");
        assert_eq!(previous_period(2026, 1), "2025-12");
    }
}
