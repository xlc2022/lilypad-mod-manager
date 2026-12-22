//! The saved GOG sign-in, shared by every GOG game.
//!
//! GOG uses OAuth 2: the user signs in on GOG's own page in their browser, GOG sends them to the app's `nxm://gog-auth`
//! link with a one-time code, and this module trades the code for tokens, refreshes them when they run out, and keeps
//! them in one JSON file in the app's data folder. The tokens never leave this module except as the `Authorization`
//! header of requests to GOG.

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

use crate::fingerprint::ScanError;
use crate::http;

/// File name of the saved sign-in inside the account folder.
pub const FILE_NAME: &str = "auth";

// The OAuth client the app has always used for GOG; its redirect is the app's nxm:// link handler.
const CLIENT_ID: &str = "58276512461627742";
const CLIENT_SECRET: &str = "211e87c957cb191888bdd333b794ee87757367883eb04f79653053302e291734";
const REDIRECT_URI: &str = "nxm://gog-auth";
const AUTH_URL: &str = "https://auth.gog.com/auth";
const TOKEN_URL: &str = "https://auth.gog.com/token";
const USER_URL: &str = "https://embed.gog.com/userData.json";

/// Refresh the access token when it has less than this many seconds left.
const REFRESH_MARGIN: i64 = 120;

/// Names the account folder (`<app data>/gog`).
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AccountRequest {
    pub folder: String,
}

/// Finishes a sign-in with the code GOG gave the app's `nxm://gog-auth` link.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SignInRequest {
    pub folder: String,
    pub code: String,
}

/// Where to send the user to sign in.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LoginUrl {
    pub url: String,
}

/// Who is signed in.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct AccountStatus {
    pub signed_in: bool,
    /// The GOG user name, when GOG told us.
    pub user_name: Option<String>,
    /// The GOG user id, or 0.
    pub user_id: u64,
}

impl AccountStatus {
    fn signed_out() -> Self {
        AccountStatus {
            signed_in: false,
            user_name: None,
            user_id: 0,
        }
    }
}

#[derive(Serialize, Deserialize, Clone)]
#[serde(rename_all = "camelCase")]
struct SavedSignIn {
    user_id: u64,
    #[serde(default)]
    user_name: Option<String>,
    access_token: String,
    refresh_token: String,
    /// Seconds since 1970 when the access token runs out.
    expires_at: i64,
}

/// GOG's answer to a token request.
#[derive(Deserialize)]
struct TokenResponse {
    access_token: String,
    refresh_token: String,
    expires_in: i64,
    #[serde(default)]
    user_id: Option<String>,
}

#[derive(Deserialize)]
struct UserData {
    #[serde(default)]
    username: Option<String>,
}

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

fn now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

fn file_path(folder: &str) -> Result<PathBuf, ScanError> {
    if folder.is_empty() {
        return Err(invalid("no account folder given"));
    }
    Ok(Path::new(folder).join(FILE_NAME))
}

/// Held while the saved sign-in is changed, never during a request, so signing out doesn't wait for GOG.
fn lock_saved() -> MutexGuard<'static, ()> {
    static SAVED: Mutex<()> = Mutex::new(());
    SAVED.lock().unwrap_or_else(PoisonError::into_inner)
}

fn load(folder: &str) -> Result<Option<SavedSignIn>, ScanError> {
    let path = file_path(folder)?;
    let bytes = match fs::read(&path) {
        Ok(bytes) => bytes,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(invalid(format!("can't read {}: {e}", path.display()))),
    };
    match serde_json::from_slice::<SavedSignIn>(&bytes) {
        Ok(saved) if !saved.refresh_token.is_empty() => Ok(Some(saved)),
        _ => Ok(None),
    }
}

fn store(folder: &str, saved: &SavedSignIn) -> Result<(), ScanError> {
    let path = file_path(folder)?;
    let dir = Path::new(folder);
    fs::create_dir_all(dir).map_err(|e| invalid(format!("can't create {}: {e}", dir.display())))?;
    let bytes = serde_json::to_vec(saved).map_err(|e| invalid(e.to_string()))?;
    let temp = dir.join(format!("{FILE_NAME}.tmp"));
    write_private(&temp, &bytes)
        .map_err(|e| invalid(format!("can't write {}: {e}", temp.display())))?;
    if let Err(e) = fs::rename(&temp, &path) {
        let _ = fs::remove_file(&temp);
        return Err(invalid(format!("can't save {}: {e}", path.display())));
    }
    Ok(())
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

fn status_of(saved: Option<&SavedSignIn>) -> AccountStatus {
    match saved {
        None => AccountStatus::signed_out(),
        Some(saved) => AccountStatus {
            signed_in: true,
            user_name: saved.user_name.clone(),
            user_id: saved.user_id,
        },
    }
}

/// The GOG page to open in the browser to sign in.
pub fn login_url() -> LoginUrl {
    LoginUrl {
        url: format!(
            "{AUTH_URL}?client_id={CLIENT_ID}&redirect_uri={}&response_type=code&layout=client2",
            http::encode(REDIRECT_URI)
        ),
    }
}

/// Who is signed in, read from the saved sign-in.
pub fn status(request: &AccountRequest) -> Result<AccountStatus, ScanError> {
    Ok(status_of(load(&request.folder)?.as_ref()))
}

/// Forgets the saved sign-in. Signing out when nobody is signed in is not an error.
pub fn sign_out(request: &AccountRequest) -> Result<AccountStatus, ScanError> {
    let _saved = lock_saved();
    forget(&request.folder)
}

/// Deletes the saved sign-in. The caller holds [`lock_saved`].
fn forget(folder: &str) -> Result<AccountStatus, ScanError> {
    let path = file_path(folder)?;
    match fs::remove_file(&path) {
        Ok(()) => {}
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(invalid(format!("can't delete {}: {e}", path.display()))),
    }
    Ok(AccountStatus::signed_out())
}

fn token_url(grant: &str, value_name: &str, value: &str) -> String {
    let mut url = format!(
        "{TOKEN_URL}?client_id={CLIENT_ID}&client_secret={CLIENT_SECRET}&grant_type={grant}&{value_name}={}",
        http::encode(value)
    );
    if grant == "authorization_code" {
        url.push_str(&format!("&redirect_uri={}", http::encode(REDIRECT_URI)));
    }
    url
}

fn parse_token(response: &http::Response, what: &str) -> Result<TokenResponse, ScanError> {
    if !response.ok() {
        return Err(invalid(format!(
            "GOG refused the {what} (HTTP {})",
            response.status
        )));
    }
    let token: TokenResponse = serde_json::from_slice(&response.body)
        .map_err(|e| invalid(format!("unexpected answer from GOG: {e}")))?;
    if token.access_token.is_empty() || token.refresh_token.is_empty() {
        return Err(invalid("GOG didn't return a sign-in"));
    }
    Ok(token)
}

fn saved_from(
    token: TokenResponse,
    user_name: Option<String>,
    previous_user_id: u64,
) -> SavedSignIn {
    SavedSignIn {
        user_id: token
            .user_id
            .as_deref()
            .and_then(|id| id.parse().ok())
            .unwrap_or(previous_user_id),
        user_name,
        access_token: token.access_token,
        refresh_token: token.refresh_token,
        expires_at: now() + token.expires_in.max(0),
    }
}

/// Trades the code from GOG's sign-in page for tokens, asks GOG for the user name, and saves the sign-in.
pub fn sign_in(request: &SignInRequest, cancel: &AtomicBool) -> Result<AccountStatus, ScanError> {
    let code = request.code.trim();
    if code.is_empty() {
        return Err(invalid("no sign-in code given"));
    }
    let response = http::get(&token_url("authorization_code", "code", code), None, cancel)?;
    let token = parse_token(&response, "sign-in")?;

    let user_name = user_name_from(http::get(USER_URL, Some(&token.access_token), cancel))?;

    let saved = saved_from(token, user_name, 0);
    let _saved = lock_saved();
    store(&request.folder, &saved)?;
    Ok(status_of(Some(&saved)))
}

/// The name in GOG's answer, if there is one. It is only for display and the sign-in code can't be used twice, so
/// signing in goes on without it.
fn user_name_from(answer: Result<http::Response, ScanError>) -> Result<Option<String>, ScanError> {
    let user = match answer {
        Ok(user) if user.ok() => user,
        Err(ScanError::Cancelled) => return Err(ScanError::Cancelled),
        _ => return Ok(None),
    };
    Ok(serde_json::from_slice::<UserData>(&user.body)
        .ok()
        .and_then(|u| u.username)
        .filter(|n| !n.is_empty()))
}

/// Answer of [`access_token_for`]: a usable access token, or why there is none.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct AccessToken {
    pub access_token: Option<String>,
    /// GOG refused the saved sign-in; it was forgotten.
    pub rejected: bool,
}

/// A usable access token for other GOG requests of the app (downloads, developer commands).
pub fn access_token_for(
    request: &AccountRequest,
    cancel: &AtomicBool,
) -> Result<AccessToken, ScanError> {
    Ok(match access_token(&request.folder, cancel)? {
        Ok(token) => AccessToken {
            access_token: Some(token),
            rejected: false,
        },
        Err(TokenError::SignedOut) => AccessToken {
            access_token: None,
            rejected: false,
        },
        Err(TokenError::Rejected) => AccessToken {
            access_token: None,
            rejected: true,
        },
    })
}

/// Why no access token could be had.
#[derive(Debug, PartialEq, Eq)]
pub enum TokenError {
    /// Nobody is signed in.
    SignedOut,
    /// GOG refused the saved sign-in; it was forgotten and the user has to sign in again.
    Rejected,
}

/// A usable access token, refreshed (and saved) first when it ran out. `Ok(Err(..))` says why there is none.
pub fn access_token(
    folder: &str,
    cancel: &AtomicBool,
) -> Result<Result<String, TokenError>, ScanError> {
    // One at a time: requests that run together must share one refresh. A second refresh with the token the first
    // one replaced could be refused, which signs the user out.
    static REFRESH: Mutex<()> = Mutex::new(());
    let _refresh = REFRESH.lock().unwrap_or_else(PoisonError::into_inner);
    let Some(saved) = load(folder)? else {
        return Ok(Err(TokenError::SignedOut));
    };
    if saved.expires_at - REFRESH_MARGIN > now() {
        return Ok(Ok(saved.access_token));
    }

    let response = http::get(
        &token_url("refresh_token", "refresh_token", &saved.refresh_token),
        None,
        cancel,
    )?;
    finish_refresh(folder, saved, &response)
}

/// Saves GOG's answer to the refresh of `used`.
fn finish_refresh(
    folder: &str,
    used: SavedSignIn,
    response: &http::Response,
) -> Result<Result<String, TokenError>, ScanError> {
    let _saved = lock_saved();

    // The user signed out, or signed in again, while GOG was asked: the answer is about a sign-in that is gone
    match load(folder)? {
        None => return Ok(Err(TokenError::SignedOut)),
        Some(current) if current.refresh_token != used.refresh_token => {
            return Ok(Ok(current.access_token));
        }
        Some(_) => {}
    }

    if matches!(response.status, 400 | 401 | 403) {
        forget(folder)?;
        return Ok(Err(TokenError::Rejected));
    }
    let token = parse_token(response, "saved sign-in")?;
    let refreshed = saved_from(token, used.user_name, used.user_id);
    store(folder, &refreshed)?;
    Ok(Ok(refreshed.access_token))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn folder(dir: &tempfile::TempDir) -> String {
        dir.path().join("gog").to_string_lossy().into_owned()
    }

    fn save(folder: &str, expires_at: i64) {
        store(
            folder,
            &SavedSignIn {
                user_id: 42,
                user_name: Some("lily".into()),
                access_token: "access".into(),
                refresh_token: "refresh".into(),
                expires_at,
            },
        )
        .unwrap();
    }

    #[test]
    fn login_url_points_at_gog_with_the_app_link() {
        let url = login_url().url;
        assert!(url.starts_with("https://auth.gog.com/auth?client_id=58276512461627742&"));
        assert!(url.contains("redirect_uri=nxm%3A%2F%2Fgog-auth"));
        assert!(url.contains("response_type=code"));
        assert!(
            !url.contains(CLIENT_SECRET),
            "the secret only goes to the token endpoint"
        );
    }

    #[test]
    fn token_urls() {
        let url = token_url("authorization_code", "code", "a b");
        assert!(url.contains(
            "grant_type=authorization_code&code=a%20b&redirect_uri=nxm%3A%2F%2Fgog-auth"
        ));
        let url = token_url("refresh_token", "refresh_token", "r");
        assert!(url.ends_with("grant_type=refresh_token&refresh_token=r"));
    }

    #[test]
    fn status_and_sign_out() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        let request = AccountRequest {
            folder: folder.clone(),
        };
        assert_eq!(status(&request).unwrap(), AccountStatus::signed_out());

        save(&folder, now() + 3600);
        assert_eq!(
            status(&request).unwrap(),
            AccountStatus {
                signed_in: true,
                user_name: Some("lily".into()),
                user_id: 42
            }
        );

        assert_eq!(sign_out(&request).unwrap(), AccountStatus::signed_out());
        assert_eq!(status(&request).unwrap(), AccountStatus::signed_out());
        sign_out(&request).unwrap();
    }

    fn answer(status: u16, body: &str) -> http::Response {
        http::Response {
            status,
            body: body.as_bytes().to_vec(),
        }
    }

    const NEW_TOKEN: &str =
        r#"{"expires_in":3600,"access_token":"new","user_id":"42","refresh_token":"new refresh"}"#;

    #[test]
    fn refresh_is_saved() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        save(&folder, 0);
        let used = load(&folder).unwrap().unwrap();
        assert_eq!(
            finish_refresh(&folder, used, &answer(200, NEW_TOKEN)).unwrap(),
            Ok("new".to_string())
        );
        let saved = load(&folder).unwrap().unwrap();
        assert_eq!(saved.refresh_token, "new refresh");
        assert_eq!(saved.user_name.as_deref(), Some("lily"));

        assert_eq!(
            finish_refresh(&folder, saved, &answer(400, "{}")).unwrap(),
            Err(TokenError::Rejected)
        );
        assert!(load(&folder).unwrap().is_none());
    }

    #[test]
    fn signing_out_during_a_refresh_stays_signed_out() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        save(&folder, 0);
        let used = load(&folder).unwrap().unwrap();
        sign_out(&AccountRequest {
            folder: folder.clone(),
        })
        .unwrap();
        assert_eq!(
            finish_refresh(&folder, used, &answer(200, NEW_TOKEN)).unwrap(),
            Err(TokenError::SignedOut)
        );
        assert!(load(&folder).unwrap().is_none());
    }

    #[test]
    fn refused_refresh_of_an_old_sign_in_keeps_the_new_one() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        save(&folder, 0);
        let mut used = load(&folder).unwrap().unwrap();
        used.refresh_token = "older".into();
        assert_eq!(
            finish_refresh(&folder, used, &answer(400, "{}")).unwrap(),
            Ok("access".to_string())
        );
        assert!(load(&folder).unwrap().is_some());
    }

    #[test]
    fn signing_in_works_without_the_user_name() {
        assert_eq!(
            user_name_from(Ok(answer(200, r#"{"username":"lily"}"#))).unwrap(),
            Some("lily".to_string())
        );
        assert_eq!(user_name_from(Ok(answer(500, ""))).unwrap(), None);
        assert_eq!(user_name_from(Err(invalid("no connection"))).unwrap(), None);
        assert!(matches!(
            user_name_from(Err(ScanError::Cancelled)),
            Err(ScanError::Cancelled)
        ));
    }

    #[test]
    fn valid_token_is_used_without_asking_gog() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        let never = AtomicBool::new(false);
        assert_eq!(
            access_token(&folder, &never).unwrap(),
            Err(TokenError::SignedOut)
        );

        save(&folder, now() + 3600);
        assert_eq!(
            access_token(&folder, &never).unwrap(),
            Ok("access".to_string())
        );
    }

    #[test]
    fn parses_gog_token_answers() {
        let ok = http::Response {
            status: 200,
            body: br#"{"expires_in":3600,"scope":"","token_type":"bearer","access_token":"a","user_id":"48628349957132247","refresh_token":"r","session_id":"s"}"#.to_vec(),
        };
        let token = parse_token(&ok, "sign-in").unwrap();
        let saved = saved_from(token, None, 0);
        assert_eq!(saved.user_id, 48628349957132247);
        assert_eq!(saved.access_token, "a");
        assert!(saved.expires_at > now());

        let refused = http::Response {
            status: 400,
            body: b"{}".to_vec(),
        };
        assert!(parse_token(&refused, "sign-in").is_err());
        let empty = http::Response {
            status: 200,
            body: br#"{"access_token":"","refresh_token":"","expires_in":1}"#.to_vec(),
        };
        assert!(parse_token(&empty, "sign-in").is_err());
    }

    #[test]
    fn damaged_file_counts_as_signed_out() {
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        fs::create_dir_all(&folder).unwrap();
        fs::write(Path::new(&folder).join("auth"), b"nope").unwrap();
        assert!(!status(&AccountRequest { folder }).unwrap().signed_in);
    }

    #[cfg(unix)]
    #[test]
    fn only_the_user_can_read_the_file() {
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().unwrap();
        let folder = folder(&dir);
        save(&folder, 0);
        let mode = fs::metadata(Path::new(&folder).join("auth"))
            .unwrap()
            .permissions()
            .mode();
        assert_eq!(mode & 0o777, 0o600);
    }
}
