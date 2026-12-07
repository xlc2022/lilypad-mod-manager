//! A small blocking HTTPS client for the store web APIs (GOG).
//!
//! TLS is rustls with the ring provider, and certificates are checked against the operating system's trust store
//! (`rustls-platform-verifier`), so the library ships no certificate bundle of its own. Proxies come from the usual
//! `HTTPS_PROXY`/`ALL_PROXY` environment variables.

use std::io::Read;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::Duration;

use ureq::tls::{RootCerts, TlsConfig, TlsProvider};
use ureq::Agent;

use crate::fingerprint::ScanError;

/// Largest response read into memory. Depot manifests of big games are a few MB compressed.
const MAX_BODY: u64 = 256 * 1024 * 1024;

// rustls marks its ring provider deprecated in favour of aws-lc-rs, which needs CMake and NASM to build on Windows.
// ring is enough for HTTPS to a few web APIs.
#[allow(deprecated)]
fn agent() -> &'static Agent {
    static AGENT: OnceLock<Agent> = OnceLock::new();
    AGENT.get_or_init(|| {
        let tls = TlsConfig::builder()
            .provider(TlsProvider::Rustls)
            .root_certs(RootCerts::PlatformVerifier)
            .unversioned_rustls_crypto_provider(Arc::new(rustls::crypto::ring::default_provider()))
            .build();
        Agent::config_builder()
            .tls_config(tls)
            .timeout_global(Some(Duration::from_secs(120)))
            .timeout_connect(Some(Duration::from_secs(20)))
            .http_status_as_error(false)
            .user_agent(concat!("LilypadModManager/", env!("CARGO_PKG_VERSION")))
            .build()
            .into()
    })
}

/// A response: status code and body.
pub struct Response {
    pub status: u16,
    pub body: Vec<u8>,
}

impl Response {
    /// True for 2xx.
    pub fn ok(&self) -> bool {
        (200..300).contains(&self.status)
    }
}

/// GETs `url`, with a bearer token if given. Network failures are errors; HTTP error statuses are not.
pub fn get(url: &str, bearer: Option<&str>, cancel: &AtomicBool) -> Result<Response, ScanError> {
    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    let mut request = agent().get(url);
    if let Some(token) = bearer {
        request = request.header("Authorization", &format!("Bearer {token}"));
    }
    let mut response = request
        .call()
        .map_err(|e| ScanError::Invalid(format!("couldn't reach {}: {e}", host(url))))?;
    let status = response.status().as_u16();
    let body = response
        .body_mut()
        .with_config()
        .limit(MAX_BODY)
        .read_to_vec()
        .map_err(|e| {
            ScanError::Invalid(format!("couldn't read the answer from {}: {e}", host(url)))
        })?;
    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    Ok(Response { status, body })
}

/// Inflates a zlib stream (GOG serves its build and depot manifests zlib-compressed).
pub fn inflate(data: &[u8]) -> Result<Vec<u8>, ScanError> {
    let mut out = Vec::new();
    flate2::read::ZlibDecoder::new(data)
        .take(MAX_BODY)
        .read_to_end(&mut out)
        .map_err(|e| ScanError::Invalid(format!("damaged compressed data: {e}")))?;
    Ok(out)
}

/// Inflates `data` when it is a zlib stream, otherwise returns it unchanged.
pub fn maybe_inflate(data: Vec<u8>) -> Result<Vec<u8>, ScanError> {
    // zlib streams start with 0x78; JSON starts with `{` or whitespace
    if data.first() == Some(&0x78) {
        inflate(&data)
    } else {
        Ok(data)
    }
}

/// Percent-encodes a query value.
pub fn encode(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for byte in value.bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(byte as char)
            }
            _ => out.push_str(&format!("%{byte:02X}")),
        }
    }
    out
}

fn host(url: &str) -> &str {
    url.split("://")
        .nth(1)
        .and_then(|rest| rest.split('/').next())
        .unwrap_or(url)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    #[test]
    fn encodes_query_values() {
        assert_eq!(encode("nxm://gog-auth"), "nxm%3A%2F%2Fgog-auth");
        assert_eq!(encode("a b&c=d"), "a%20b%26c%3Dd");
        assert_eq!(encode("AZaz09-_.~"), "AZaz09-_.~");
    }

    #[test]
    fn inflates_zlib_and_passes_json_through() {
        let mut encoder =
            flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
        encoder.write_all(b"{\"a\":1}").unwrap();
        let compressed = encoder.finish().unwrap();
        assert_eq!(maybe_inflate(compressed).unwrap(), b"{\"a\":1}");
        assert_eq!(maybe_inflate(b"{\"a\":1}".to_vec()).unwrap(), b"{\"a\":1}");
        assert!(inflate(&[0x78, 0x9c, 1, 2, 3]).is_err());
    }

    /// Needs the network: `cargo test --release -- --ignored`.
    #[test]
    #[ignore]
    fn reaches_an_https_site_with_the_system_certificates() {
        let response = get("https://crates.io/", None, &AtomicBool::new(false)).unwrap();
        assert!(response.status > 0);
    }

    #[test]
    fn names_the_host_in_errors() {
        assert_eq!(host("https://auth.gog.com/token?x=1"), "auth.gog.com");
    }
}
