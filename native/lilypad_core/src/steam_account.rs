//! The saved Steam sign-in, shared by every Steam game.
//!
//! The sign-in is a Steam refresh token (a JWT) plus the account name, kept in one small JSON file in the app's
//! data folder: `{"Username": "...", "RefreshToken": "..."}`. The shape is the one the app wrote before this module
//! existed, so a sign-in saved by an older build keeps working. The token itself is obtained by SteamKit2 (QR code
//! sign-in); this module stores it, says who is signed in and until when, and forgets it on sign-out.
//!
//! The token is never written to logs or returned except by [`credentials`], which the Steam connection needs to
//! log on.

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use base64::Engine;
use serde::{Deserialize, Serialize};

use crate::fingerprint::ScanError;

/// File name of the saved sign-in inside the account folder.
pub const FILE_NAME: &str = "auth";

/// Names the account folder (`<app data>/steam`).
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AccountRequest {
    pub folder: String,
}

/// Saves a new sign-in, replacing any earlier one.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveRequest {
    pub folder: String,
    pub account_name: String,
    pub refresh_token: String,
}

/// Who is signed in.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct AccountStatus {
    /// A sign-in is saved.
    pub signed_in: bool,
    /// The account name used to sign in.
    pub account_name: Option<String>,
    /// SteamID64 from the token, or 0 when the token doesn't say.
    pub steam_id: u64,
    /// When the token stops working, in seconds since 1970, if the token says.
    pub expires_at: Option<i64>,
}

impl AccountStatus {
    fn signed_out() -> Self {
        AccountStatus {
            signed_in: false,
            account_name: None,
            steam_id: 0,
            expires_at: None,
        }
    }
}

/// What the Steam connection needs to log on.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Credentials {
    pub account_name: String,
    pub refresh_token: String,
}

#[derive(Serialize, Deserialize)]
struct SavedSignIn {
    #[serde(rename = "Username")]
    username: String,
    #[serde(rename = "RefreshToken")]
    refresh_token: String,
}

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

fn file_path(folder: &str) -> Result<PathBuf, ScanError> {
    if folder.is_empty() {
        return Err(invalid("no account folder given"));
    }
    Ok(Path::new(folder).join(FILE_NAME))
}

/// Reads the saved sign-in. A missing, empty or damaged file counts as signed out.
fn load(folder: &str) -> Result<Option<SavedSignIn>, ScanError> {
    let path = file_path(folder)?;
    let bytes = match fs::read(&path) {
        Ok(bytes) => bytes,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(invalid(format!("can't read {}: {e}", path.display()))),
    };
    let saved: SavedSignIn = match serde_json::from_slice(&bytes) {
        Ok(saved) => saved,
        Err(_) => return Ok(None),
    };
    if saved.username.is_empty() || saved.refresh_token.is_empty() {
        return Ok(None);
    }
    Ok(Some(saved))
}

/// The claims of a Steam token that matter here.
#[derive(Deserialize, Default)]
struct Claims {
    sub: Option<String>,
    exp: Option<i64>,
}

/// Reads the payload of a JWT without checking its signature (Steam checks it; this is only for display).
fn claims(token: &str) -> Claims {
    let Some(payload) = token.split('.').nth(1) else {
        return Claims::default();
    };
    let engine = base64::engine::general_purpose::URL_SAFE_NO_PAD;
    let Ok(bytes) = engine.decode(payload.trim_end_matches('=')) else {
        return Claims::default();
    };
    serde_json::from_slice(&bytes).unwrap_or_default()
}

fn status_of(saved: Option<&SavedSignIn>) -> AccountStatus {
    match saved {
        None => AccountStatus::signed_out(),
        Some(saved) => {
            let claims = claims(&saved.refresh_token);
            AccountStatus {
                signed_in: true,
                account_name: Some(saved.username.clone()),
                steam_id: claims.sub.and_then(|s| s.parse().ok()).unwrap_or(0),
                expires_at: claims.exp,
            }
        }
    }
}

/// Who is signed in, read from the saved sign-in.
pub fn status(request: &AccountRequest) -> Result<AccountStatus, ScanError> {
    Ok(status_of(load(&request.folder)?.as_ref()))
}

/// The saved account name and token, for logging on to Steam. Fails when nobody is signed in.
pub fn credentials(request: &AccountRequest) -> Result<Credentials, ScanError> {
    match load(&request.folder)? {
        Some(saved) => Ok(Credentials {
            account_name: saved.username,
            refresh_token: saved.refresh_token,
        }),
        None => Err(invalid("not signed in to Steam")),
    }
}

/// Saves a sign-in, replacing any earlier one. The file is written next to the old one and then renamed over it,
/// so a crash never leaves half a file; on Linux only the user can read it.
pub fn save(request: &SaveRequest) -> Result<AccountStatus, ScanError> {
    if request.account_name.is_empty() || request.refresh_token.is_empty() {
        return Err(invalid("account name and token are required"));
    }
    let path = file_path(&request.folder)?;
    let folder = Path::new(&request.folder);
    fs::create_dir_all(folder)
        .map_err(|e| invalid(format!("can't create {}: {e}", folder.display())))?;

    let saved = SavedSignIn {
        username: request.account_name.clone(),
        refresh_token: request.refresh_token.clone(),
    };
    let bytes = serde_json::to_vec(&saved).map_err(|e| invalid(e.to_string()))?;

    let temp = folder.join(format!("{FILE_NAME}.tmp"));
    write_private(&temp, &bytes)
        .map_err(|e| invalid(format!("can't write {}: {e}", temp.display())))?;
    if let Err(e) = fs::rename(&temp, &path) {
        let _ = fs::remove_file(&temp);
        return Err(invalid(format!("can't save {}: {e}", path.display())));
    }
    Ok(status_of(Some(&saved)))
}

#[cfg(unix)]
fn write_private(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    use std::os::unix::fs::OpenOptionsExt;
    let mut file = fs::OpenOptions::new()
        .write(true)
        .create(true)
        .truncate(true)
        .mode(0o600)
        .open(path)?;
    file.write_all(bytes)?;
    file.sync_all()
}

#[cfg(not(unix))]
fn write_private(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    let mut file = fs::File::create(path)?;
    file.write_all(bytes)?;
    file.sync_all()
}

/// Forgets the saved sign-in on this computer. Signing out when nobody is signed in is not an error.
pub fn sign_out(request: &AccountRequest) -> Result<AccountStatus, ScanError> {
    let path = file_path(&request.folder)?;
    match fs::remove_file(&path) {
        Ok(()) => {}
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(invalid(format!("can't delete {}: {e}", path.display()))),
    }
    Ok(AccountStatus::signed_out())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn token(payload: &str) -> String {
        let engine = base64::engine::general_purpose::URL_SAFE_NO_PAD;
        format!(
            "eyJhbGciOiJFZERTQSJ9.{}.c2lnbmF0dXJl",
            engine.encode(payload)
        )
    }

    fn folder(dir: &tempfile::TempDir) -> String {
        dir.path().join("steam").to_string_lossy().into_owned()
    }

    #[test]
    fn signed_out_when_no_file() {
        let dir = tempfile::tempdir().unwrap();
        let request = AccountRequest {
            folder: folder(&dir),
        };
        assert_eq!(status(&request).unwrap(), AccountStatus::signed_out());
        assert!(credentials(&request).is_err());
    }

    #[test]
    fn save_status_credentials_sign_out() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        let token = token(
            r#"{"iss":"steam","sub":"76561197960287930","aud":["client","web"],"exp":1800000000}"#,
        );
        let saved = save(&SaveRequest {
            folder: folder.clone(),
            account_name: "gabelogannewell".into(),
            refresh_token: token.clone(),
        })
        .unwrap();
        let expected = AccountStatus {
            signed_in: true,
            account_name: Some("gabelogannewell".into()),
            steam_id: 76561197960287930,
            expires_at: Some(1800000000),
        };
        assert_eq!(saved, expected);

        let request = AccountRequest {
            folder: folder.clone(),
        };
        assert_eq!(status(&request).unwrap(), expected);
        let credentials = credentials(&request).unwrap();
        assert_eq!(credentials.account_name, "gabelogannewell");
        assert_eq!(credentials.refresh_token, token);
        assert!(!Path::new(&folder).join("auth.tmp").exists());

        assert_eq!(sign_out(&request).unwrap(), AccountStatus::signed_out());
        assert_eq!(status(&request).unwrap(), AccountStatus::signed_out());
        // Signing out twice is fine
        assert_eq!(sign_out(&request).unwrap(), AccountStatus::signed_out());
    }

    #[test]
    fn reads_the_file_older_builds_wrote() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        fs::create_dir_all(&folder).unwrap();
        // System.Text.Json output of the old C# AuthData class
        fs::write(
            Path::new(&folder).join("auth"),
            r#"{"Username":"someone","RefreshToken":"not-a-jwt"}"#,
        )
        .unwrap();
        let status = status(&AccountRequest { folder }).unwrap();
        assert!(status.signed_in);
        assert_eq!(status.account_name.as_deref(), Some("someone"));
        // A token we can't read still counts as signed in; Steam decides whether it works
        assert_eq!(status.steam_id, 0);
        assert_eq!(status.expires_at, None);
    }

    #[test]
    fn damaged_file_counts_as_signed_out() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        fs::create_dir_all(&folder).unwrap();
        fs::write(Path::new(&folder).join("auth"), b"\0\0garbage").unwrap();
        assert!(!status(&AccountRequest { folder }).unwrap().signed_in);
    }

    #[test]
    fn rejects_empty_values() {
        let dir = tempfile::tempdir().unwrap();
        assert!(save(&SaveRequest {
            folder: folder(&dir),
            account_name: String::new(),
            refresh_token: "x".into(),
        })
        .is_err());
        assert!(status(&AccountRequest {
            folder: String::new()
        })
        .is_err());
    }

    #[cfg(unix)]
    #[test]
    fn only_the_user_can_read_the_file() {
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        save(&SaveRequest {
            folder: folder.clone(),
            account_name: "a".into(),
            refresh_token: "b".into(),
        })
        .unwrap();
        let mode = fs::metadata(Path::new(&folder).join("auth"))
            .unwrap()
            .permissions()
            .mode();
        assert_eq!(mode & 0o777, 0o600);
    }
}
