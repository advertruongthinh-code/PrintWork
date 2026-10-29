use std::path::Path;

use printwork_server::config::Config;
use printwork_server::db;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let config_path = std::env::args()
        .nth(1)
        .unwrap_or_else(|| "printwork.toml".to_string());
    let config = Config::load(Path::new(&config_path))?;
    let mut conn = db::open(&config.db_path)?;
    db::migrate(&mut conn)?;
    println!(
        "printwork-server: database ready at {}",
        config.db_path.display()
    );
    Ok(())
}
