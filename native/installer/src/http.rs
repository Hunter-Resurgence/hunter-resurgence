//! GET over WinHTTP, one hop at a time: the caller decides about each redirect. WinHTTP uses Windows' own proxy settings, certificates and TLS.

use crate::wide;
use std::ffi::c_void;
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::{ERROR_INSUFFICIENT_BUFFER, GetLastError};
use windows_sys::Win32::Networking::WinHttp::*;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Url {
    pub secure: bool,
    pub host: String,
    pub port: u16,
    /// The path with its query, as it was given: a signed address must reach the server unchanged.
    pub path: String,
}

impl Url {
    pub fn parse(text: &str) -> Option<Url> {
        let (secure, rest) = if let Some(rest) = text.strip_prefix("https://") {
            (true, rest)
        } else {
            (false, text.strip_prefix("http://")?)
        };
        let (authority, path) = rest.split_at(rest.find('/').unwrap_or(rest.len()));
        let (host, port) = match authority.split_once(':') {
            Some((host, port)) => (host, port.parse().ok()?),
            None => (authority, if secure { 443 } else { 80 }),
        };
        let host_ok = !host.is_empty()
            && host
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-');
        let path_ok = path.bytes().all(|b| b.is_ascii_graphic());
        (host_ok && path_ok).then(|| Url {
            secure,
            host: host.to_ascii_lowercase(),
            port,
            path: if path.is_empty() { "/" } else { path }.into(),
        })
    }

    /// The address a `Location` header names: a whole one, or a path on this host. Never from https to http.
    pub fn join(&self, location: &str) -> Option<Url> {
        let next = if location.starts_with('/') && !location.starts_with("//") {
            let scheme = if self.secure { "https" } else { "http" };
            Url::parse(&format!("{scheme}://{}:{}{location}", self.host, self.port))
        } else {
            Url::parse(location)
        };
        next.filter(|next| next.secure || !self.secure)
    }
}

/// A WinHTTP handle, closed when dropped.
struct Handle(*mut c_void);

impl Handle {
    fn new(raw: *mut c_void) -> Result<Handle, u32> {
        if raw.is_null() {
            Err(unsafe { GetLastError() })
        } else {
            Ok(Handle(raw))
        }
    }
}

impl Drop for Handle {
    fn drop(&mut self) {
        unsafe { WinHttpCloseHandle(self.0) };
    }
}

fn check(ok: i32) -> Result<(), u32> {
    if ok != 0 {
        Ok(())
    } else {
        Err(unsafe { GetLastError() })
    }
}

pub struct Session(Handle);

/// An answer whose headers have arrived. The fields drop in this order: the request before its connection.
pub struct Response {
    request: Handle,
    _connection: Handle,
    pub status: u32,
}

impl Session {
    pub fn new() -> Result<Session, u32> {
        let version = option_env!("INSTALLER_VERSION").unwrap_or("0.0.0");
        let agent = wide(&format!("HunterResurgence-Installer/{version}"));
        let session = Handle::new(unsafe {
            WinHttpOpen(
                agent.as_ptr(),
                WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                null(),
                null(),
                0,
            )
        })?;
        // milliseconds to resolve, connect, send and receive: a connection silent for 30 s counts as broken
        check(unsafe { WinHttpSetTimeouts(session.0, 15_000, 15_000, 30_000, 30_000) })?;
        Ok(Session(session))
    }

    /// Errors are WinHTTP's codes.
    pub fn get(&self, url: &Url, headers: &str) -> Result<Response, u32> {
        let host = wide(&url.host);
        let path = wide(&url.path);
        let verb = wide("GET");
        let mut flags = WINHTTP_FLAG_ESCAPE_DISABLE | WINHTTP_FLAG_ESCAPE_DISABLE_QUERY;
        if url.secure {
            flags |= WINHTTP_FLAG_SECURE;
        }
        unsafe {
            let connection = Handle::new(WinHttpConnect(self.0.0, host.as_ptr(), url.port, 0))?;
            let request = Handle::new(WinHttpOpenRequest(
                connection.0,
                verb.as_ptr(),
                path.as_ptr(),
                null(),
                null(),
                null(),
                flags,
            ))?;
            let off = WINHTTP_DISABLE_REDIRECTS | WINHTTP_DISABLE_COOKIES;
            check(WinHttpSetOption(
                request.0,
                WINHTTP_OPTION_DISABLE_FEATURE,
                (&raw const off).cast(),
                size_of_val(&off) as u32,
            ))?;
            let headers = wide(headers);
            check(WinHttpSendRequest(
                request.0,
                headers.as_ptr(),
                u32::MAX,
                null(),
                0,
                0,
                0,
            ))?;
            check(WinHttpReceiveResponse(request.0, null_mut()))?;
            let mut response = Response {
                request,
                _connection: connection,
                status: 0,
            };
            response.status = response
                .query(WINHTTP_QUERY_STATUS_CODE, None)
                .and_then(|s| s.parse().ok())
                .ok_or(ERROR_WINHTTP_INVALID_SERVER_RESPONSE)?;
            Ok(response)
        }
    }
}

impl Response {
    pub fn header(&self, name: &str) -> Option<String> {
        self.query(WINHTTP_QUERY_CUSTOM, Some(name))
    }

    fn query(&self, what: u32, name: Option<&str>) -> Option<String> {
        let name = name.map(wide);
        let name = name.as_ref().map_or(null(), |n| n.as_ptr());
        let mut bytes = 0u32;
        let ask = |buffer: *mut u16, bytes: &mut u32| unsafe {
            WinHttpQueryHeaders(self.request.0, what, name, buffer.cast(), bytes, null_mut())
        };
        if ask(null_mut(), &mut bytes) != 0
            || unsafe { GetLastError() } != ERROR_INSUFFICIENT_BUFFER
        {
            return None;
        }
        let mut text = vec![0u16; bytes as usize / 2];
        if ask(text.as_mut_ptr(), &mut bytes) == 0 {
            return None;
        }
        // without the terminating nul
        text.truncate(bytes as usize / 2);
        String::from_utf16(&text).ok()
    }

    /// The next bytes of the body; 0 at its end.
    pub fn read(&mut self, buffer: &mut [u8]) -> Result<usize, u32> {
        let mut read = 0u32;
        check(unsafe {
            WinHttpReadData(
                self.request.0,
                buffer.as_mut_ptr().cast(),
                buffer.len() as u32,
                &mut read,
            )
        })?;
        Ok(read as usize)
    }
}

#[cfg(test)]
mod tests {
    use super::Url;

    #[test]
    fn an_address_keeps_its_query_as_it_is() {
        let url =
            Url::parse("https://Files.example/a%20b?se=2026-12-27T21%3A05&sig=x%2By").unwrap();
        assert_eq!(
            (url.secure, url.host.as_str(), url.port),
            (true, "files.example", 443)
        );
        assert_eq!(url.path, "/a%20b?se=2026-12-27T21%3A05&sig=x%2By");
    }

    #[test]
    fn a_redirect_may_be_a_path_or_a_whole_address() {
        let url = Url::parse("https://a.example/x").unwrap();
        assert_eq!(
            url.join("/y?z").unwrap(),
            Url::parse("https://a.example/y?z").unwrap()
        );
        assert_eq!(url.join("https://b.example/z").unwrap().host, "b.example");
    }

    #[test]
    fn a_redirect_never_leaves_https() {
        let secure = Url::parse("https://a.example/x").unwrap();
        assert_eq!(secure.join("http://a.example/x"), None);
        let plain = Url::parse("http://a.example/x").unwrap();
        assert!(plain.join("https://a.example/x").unwrap().secure);
    }

    #[test]
    fn what_is_no_web_address_is_refused() {
        for bad in [
            "file:///C:/x.exe",
            "//b.example/x",
            "https://",
            "https://user@b.example/x",
            "https://b.example/a b",
            "https://b.example/a\r\nHost: c",
        ] {
            assert_eq!(Url::parse(bad), None, "{bad}");
        }
        let url = Url::parse("https://a.example/x").unwrap();
        assert_eq!(url.join("//b.example/x"), None);
    }
}
