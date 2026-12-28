//! Whose file is it? Windows checks the Authenticode signature; then the signer must be our publisher.

use crate::wide;
use std::fs::File;
use std::io;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::ptr::null_mut;
use windows_sys::Win32::Foundation::{
    CERT_E_REVOCATION_FAILURE, CRYPT_E_NO_REVOCATION_CHECK, CRYPT_E_REVOCATION_OFFLINE, HANDLE,
    HWND, TRUST_E_NOSIGNATURE,
};
use windows_sys::Win32::Security::Cryptography::{
    CERT_CONTEXT, CERT_NAME_ATTR_TYPE, CERT_NAME_ISSUER_FLAG, CertGetNameStringW,
    szOID_COMMON_NAME, szOID_ORGANIZATION_NAME,
};
use windows_sys::Win32::Security::WinTrust::*;
use windows_sys::Win32::Storage::FileSystem::GetFinalPathNameByHandleW;

/// The signer's common name and the organisation of the certificate authority that issued his certificate.
/// Not the certificate itself (thumbprint, key, serial number): a renewed one keeps both names, so this program goes on working without a new version.
/// The authority belongs to the rule because it is who checked the name: the same name from another authority can be somebody else.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Publisher {
    pub name: String,
    pub issuer: String,
}

impl Publisher {
    /// The names on the certificate that signs this program too: its workflow reads them from there (.github/workflows/installer.yml). `None` in a build without them.
    pub fn built_in() -> Option<Publisher> {
        let set = |v: Option<&str>| v.filter(|v| !v.is_empty()).map(String::from);
        Some(Publisher {
            name: set(option_env!("INSTALLER_PUBLISHER"))?,
            issuer: set(option_env!("INSTALLER_ISSUER"))?,
        })
    }
}

/// Ok when `file` has a valid signature of `publisher`; else why not. `path` is only the file's name for Windows: the bytes are read through `file`.
pub fn check(file: &File, path: &Path, publisher: Option<&Publisher>) -> Result<(), String> {
    let Some(publisher) = publisher else {
        return Err("no publisher in this build".into());
    };
    let mut result = signer(file, path, WTD_REVOKE_WHOLECHAIN);
    // The authority's revocation servers can be down or cut off from the player: only an answer "revoked" refuses, not a missing one
    if let Err(
        CERT_E_REVOCATION_FAILURE | CRYPT_E_REVOCATION_OFFLINE | CRYPT_E_NO_REVOCATION_CHECK,
    ) = result
    {
        result = signer(file, path, WTD_REVOKE_NONE);
    }
    match result {
        Ok(signer) if signer == *publisher => Ok(()),
        Ok(signer) => Err(format!("{} ({})", signer.name, signer.issuer)),
        Err(code) => Err(format!("0x{code:08X}")),
    }
}

/// The signer of a validly signed file, else WinVerifyTrust's error.
fn signer(
    file: &File,
    path: &Path,
    revocation: WINTRUST_DATA_REVOCATION_CHECKS,
) -> Result<Publisher, i32> {
    let path = wide(&path.to_string_lossy());
    let mut subject = WINTRUST_FILE_INFO {
        cbStruct: size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: path.as_ptr(),
        hFile: file.as_raw_handle() as HANDLE,
        pgKnownSubject: null_mut(),
    };
    let mut data = WINTRUST_DATA {
        cbStruct: size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        fdwRevocationChecks: revocation,
        dwUnionChoice: WTD_CHOICE_FILE,
        Anonymous: WINTRUST_DATA_0 {
            pFile: &mut subject,
        },
        dwStateAction: WTD_STATEACTION_VERIFY,
        // the root is trusted by being in Windows' list, it has nobody above it who could revoke it
        dwProvFlags: if revocation == WTD_REVOKE_NONE {
            WTD_REVOCATION_CHECK_NONE
        } else {
            WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
        },
        ..Default::default()
    };
    let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    unsafe {
        let no_window = -1isize as HWND;
        let trusted = WinVerifyTrust(no_window, &mut action, (&raw mut data).cast());
        // the certificate Windows has just verified, not one read from the file a second time
        let result = if trusted != 0 {
            Err(trusted)
        } else {
            certificate(data.hWVTStateData)
                .map(|certificate| Publisher {
                    name: name(certificate, 0, szOID_COMMON_NAME),
                    issuer: name(certificate, CERT_NAME_ISSUER_FLAG, szOID_ORGANIZATION_NAME),
                })
                .ok_or(TRUST_E_NOSIGNATURE)
        };
        data.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrust(no_window, &mut action, (&raw mut data).cast());
        result
    }
}

/// The signer's certificate in WinVerifyTrust's state, valid until that is closed.
unsafe fn certificate(state: HANDLE) -> Option<*const CERT_CONTEXT> {
    unsafe {
        let provider = WTHelperProvDataFromStateData(state);
        if provider.is_null() {
            return None;
        }
        let signer = WTHelperGetProvSignerFromChain(provider, 0, 0, 0).as_ref()?;
        let certificate = signer.pasCertChain.as_ref()?.pCert;
        (!certificate.is_null()).then_some(certificate)
    }
}

/// One attribute of the subject's or issuer's name; empty when it has none.
unsafe fn name(certificate: *const CERT_CONTEXT, flags: u32, oid: *const u8) -> String {
    unsafe {
        let ask = |buffer: *mut u16, len: u32| {
            CertGetNameStringW(
                certificate,
                CERT_NAME_ATTR_TYPE,
                flags,
                oid.cast(),
                buffer,
                len,
            )
        };
        let mut text = vec![0u16; ask(null_mut(), 0) as usize];
        ask(text.as_mut_ptr(), text.len() as u32);
        text.pop();
        String::from_utf16_lossy(&text)
    }
}

/// Where the open file really is, without links on the way: a folder link swapped after the check cannot lead to another file.
pub fn real_path(file: &File) -> io::Result<PathBuf> {
    let ask = |buffer: &mut [u16]| unsafe {
        GetFinalPathNameByHandleW(
            file.as_raw_handle() as HANDLE,
            buffer.as_mut_ptr(),
            buffer.len() as u32,
            0,
        )
    };
    let mut text = vec![0u16; ask(&mut []) as usize];
    let len = ask(&mut text) as usize;
    if len == 0 || len >= text.len() {
        return Err(io::Error::last_os_error());
    }
    let path = String::from_utf16_lossy(&text[..len]);
    // the Setup gets the usual form of its path
    Ok(match path.strip_prefix(r"\\?\UNC\") {
        Some(share) => format!(r"\\{share}").into(),
        None => path.strip_prefix(r"\\?\").unwrap_or(&path).into(),
    })
}
