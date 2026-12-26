//! The signed payload: code the server may hand a launch, run by `init` once the fixes are applied, only when it is signed with the key this build has built in.
//!
//! The blob, little-endian:
//!
//! | at | size | |
//! |---|---|---|
//! | 0 | 4 | `HRPL` |
//! | 4 | 2 | format, 1 |
//! | 6 | 2 | 0 |
//! | 8 | 4 | the build's version |
//! | 12 | 4 | the entry, an offset into the code |
//! | 16 | 8 | the expiry, seconds since 1970 |
//! | 24 | 32 | the SHA-256 of the exe it is built for |
//! | 56 | 4 | the code's length `n` |
//! | 60 | n | the code |
//! | 60 + n | 64 | the Ed25519 signature of the bytes before it |

use ed25519_dalek::{Signature, VerifyingKey};

#[cfg(windows)]
use crate::block::{Line, status};
#[cfg(windows)]
use crate::tag::PayloadContext;

include!(concat!(env!("OUT_DIR"), "/payload_key.rs"));

pub const MAGIC: [u8; 4] = *b"HRPL";
pub const FORMAT: u16 = 1;
const HEADER: usize = 60;
const SIGNATURE: usize = 64;

/// A verified payload; `code` still points into the blob.
pub struct Payload<'a> {
    pub version: u32,
    pub entry: u32,
    pub code: &'a [u8],
}

/// The payload's entry: 0 when it started, 1 when it found the game's memory changed (the launcher ends the game), anything else an error code.
pub type Entry = extern "system" fn(*const crate::tag::PayloadContext) -> u32;

/// The payload in `blob` when it is well formed, signed with `key`, at least `min_version`, not expired at `now` (seconds since 1970) and built for the exe that hashes to `exe_sha256`; else why not, checked in that order.
pub fn verify<'a>(
    blob: &'a [u8],
    key: Option<&[u8; 32]>,
    min_version: u32,
    now: u64,
    exe_sha256: &[u8; 32],
) -> Result<Payload<'a>, String> {
    let Some(key) = key else {
        return Err("no payload key is built in".into());
    };
    let not = || Err("not a payload".to_string());
    if blob.len() < HEADER + SIGNATURE
        || blob[..4] != MAGIC
        || u16_at(blob, 4) != FORMAT
        || u16_at(blob, 6) != 0
    {
        return not();
    }
    let code_len = u32_at(blob, 56) as usize;
    let entry = u32_at(blob, 12);
    if blob.len() - HEADER - SIGNATURE != code_len || entry as usize >= code_len {
        return not();
    }
    let (signed, signature) = blob.split_at(HEADER + code_len);
    let Ok(signature) = <[u8; SIGNATURE]>::try_from(signature) else {
        return not();
    };
    let signature = Signature::from_bytes(&signature);
    if VerifyingKey::from_bytes(key)
        .and_then(|k| k.verify_strict(signed, &signature))
        .is_err()
    {
        return Err("bad signature".into());
    }
    let version = u32_at(blob, 8);
    if version < min_version {
        return Err(format!(
            "version {version} is below the minimum {min_version}"
        ));
    }
    if now >= u64::from(u32_at(blob, 16)) | (u64::from(u32_at(blob, 20)) << 32) {
        return Err("expired".into());
    }
    if blob[24..56] != exe_sha256[..] {
        return Err("for another exe".into());
    }
    Ok(Payload {
        version,
        entry,
        code: &signed[HEADER..],
    })
}

fn u16_at(b: &[u8], at: usize) -> u16 {
    u16::from_le_bytes([b[at], b[at + 1]])
}

fn u32_at(b: &[u8], at: usize) -> u32 {
    u32::from_le_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]])
}

/// Copies the code to a page of its own, executable and no longer writable, and returns its entry; `None` when Windows gives no such page.
#[cfg(windows)]
pub fn map(payload: &Payload) -> Option<Entry> {
    use windows_sys::Win32::System::Diagnostics::Debug::FlushInstructionCache;
    use windows_sys::Win32::System::Memory::{
        MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READ, PAGE_READWRITE, VirtualAlloc,
        VirtualFree, VirtualProtect,
    };
    use windows_sys::Win32::System::Threading::GetCurrentProcess;

    let len = payload.code.len();
    // SAFETY: the page is new and `len` bytes long; the entry lies inside the code (`verify`).
    unsafe {
        let base = VirtualAlloc(
            core::ptr::null(),
            len,
            MEM_COMMIT | MEM_RESERVE,
            PAGE_READWRITE,
        );
        if base.is_null() {
            return None;
        }
        core::ptr::copy_nonoverlapping(payload.code.as_ptr(), base.cast::<u8>(), len);
        let mut old = 0;
        if VirtualProtect(base, len, PAGE_EXECUTE_READ, &mut old) == 0 {
            VirtualFree(base, 0, MEM_RELEASE);
            return None;
        }
        FlushInstructionCache(GetCurrentProcess(), base, len);
        Some(core::mem::transmute::<usize, Entry>(
            base as usize + payload.entry as usize,
        ))
    }
}

/// What `verify` checks a blob against.
#[cfg(windows)]
pub struct Trust<'a> {
    pub key: Option<&'a [u8; 32]>,
    pub min_version: u32,
    /// Seconds since 1970.
    pub now: u64,
}

/// Verifies, maps and calls the payload in `blob`, telling `report` the outcome (no line when the game must not run). `exe_sha256` reads the exe's hash, only when `trust` has a key;
/// `wipe` zeroes the page the launcher wrote the blob to, whatever the outcome and before the payload runs (`blob`, a copy of it, is not zeroed). The status that ends the start (`status::TAMPERED`), or `None` when the game starts.
#[cfg(windows)]
pub fn run(
    blob: &[u8],
    trust: &Trust,
    exe_sha256: impl FnOnce() -> Option<[u8; 32]>,
    wipe: impl FnOnce(),
    context: &PayloadContext,
    report: &mut dyn FnMut(Line),
) -> Option<u32> {
    // without a key `verify` refuses before it compares the exe, which then need not be read
    let exe = if trust.key.is_some() {
        exe_sha256()
    } else {
        Some([0; 32])
    };
    let mapped = match exe {
        None => Err("the exe could not be read".to_owned()),
        Some(exe) => verify(blob, trust.key, trust.min_version, trust.now, &exe)
            .and_then(|p| map(&p).ok_or_else(|| "the payload could not be mapped".to_owned())),
    };
    // the launcher's page is zeroed whatever the outcome; the caller's copy (`blob`) is freed later without zeroing
    wipe();
    match mapped {
        Err(why) => report(Line::NotApplied(&why)),
        Ok(entry) => match entry(context) {
            0 => report(Line::Applied),
            1 => return Some(status::TAMPERED),
            code => report(Line::NotApplied(&format!(
                "the payload did not start (code {code})"
            ))),
        },
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use ed25519_dalek::{Signer, SigningKey};

    const EXE: [u8; 32] = [7; 32];
    const NOW: u64 = 1_800_000_000;
    const MIN: u32 = 3;

    fn signer() -> SigningKey {
        SigningKey::from_bytes(&[42; 32])
    }

    fn key() -> [u8; 32] {
        signer().verifying_key().to_bytes()
    }

    struct Blob {
        format: u16,
        version: u32,
        entry: u32,
        expiry: u64,
        exe: [u8; 32],
        code: Vec<u8>,
    }

    impl Default for Blob {
        fn default() -> Self {
            Blob {
                format: FORMAT,
                version: 5,
                entry: 1,
                expiry: NOW + 3600,
                exe: EXE,
                code: vec![0x90, 0x31, 0xC0, 0xC3],
            }
        }
    }

    impl Blob {
        fn unsigned(&self) -> Vec<u8> {
            let mut b = MAGIC.to_vec();
            b.extend(self.format.to_le_bytes());
            b.extend([0, 0]);
            b.extend(self.version.to_le_bytes());
            b.extend(self.entry.to_le_bytes());
            b.extend(self.expiry.to_le_bytes());
            b.extend(self.exe);
            b.extend((self.code.len() as u32).to_le_bytes());
            b.extend(&self.code);
            b
        }

        fn signed(&self) -> Vec<u8> {
            seal(self.unsigned(), &signer())
        }
    }

    /// `bytes` followed by their signature with `by`.
    fn seal(mut bytes: Vec<u8>, by: &SigningKey) -> Vec<u8> {
        let signature = by.sign(&bytes).to_bytes();
        bytes.extend(signature);
        bytes
    }

    fn check(blob: &[u8]) -> Result<(u32, u32, Vec<u8>), String> {
        verify(blob, Some(&key()), MIN, NOW, &EXE).map(|p| (p.version, p.entry, p.code.to_vec()))
    }

    #[test]
    fn accepts_a_signed_payload() {
        let blob = Blob::default().signed();
        assert_eq!(blob.len(), 124 + 4);
        assert_eq!(check(&blob), Ok((5, 1, vec![0x90, 0x31, 0xC0, 0xC3])));
    }

    #[test]
    fn accepts_nothing_without_a_key() {
        let blob = Blob::default().signed();
        assert_eq!(
            verify(&blob, None, 0, NOW, &EXE).err().as_deref(),
            Some("no payload key is built in")
        );
    }

    #[test]
    fn refuses_what_is_not_a_payload() {
        let good = Blob::default().unsigned();
        let changed = |at: usize, value: u8| {
            let mut b = good.clone();
            b[at] = value;
            seal(b, &signer())
        };
        let cases = [
            ("empty", Vec::new()),
            ("shorter than a header and a signature", vec![0; 123]),
            ("another magic", changed(0, b'X')),
            (
                "format 2",
                Blob {
                    format: 2,
                    ..Blob::default()
                }
                .signed(),
            ),
            ("reserved bytes set", changed(6, 1)),
            ("a code length too long", changed(56, 5)),
            ("a code length too short", changed(56, 3)),
            (
                "an entry past the code",
                Blob {
                    entry: 4,
                    ..Blob::default()
                }
                .signed(),
            ),
            (
                "no code",
                Blob {
                    entry: 0,
                    code: Vec::new(),
                    ..Blob::default()
                }
                .signed(),
            ),
            (
                "a signature cut short",
                Blob::default().signed()[..127].to_vec(),
            ),
            (
                "bytes after the signature",
                [Blob::default().signed(), vec![0]].concat(),
            ),
        ];
        for (case, blob) in cases {
            assert_eq!(
                check(&blob).err().as_deref(),
                Some("not a payload"),
                "{case}"
            );
        }
    }

    #[test]
    fn refuses_a_bad_signature() {
        let mut changed_code = Blob::default().signed();
        changed_code[61] ^= 1;
        let mut changed_signature = Blob::default().signed();
        changed_signature[127] ^= 1;
        let other_key = seal(
            Blob::default().unsigned(),
            &SigningKey::from_bytes(&[43; 32]),
        );
        for blob in [changed_code, changed_signature, other_key] {
            assert_eq!(check(&blob).err().as_deref(), Some("bad signature"));
        }
    }

    #[test]
    fn refuses_a_version_below_the_minimum() {
        assert_eq!(
            check(
                &Blob {
                    version: MIN - 1,
                    ..Blob::default()
                }
                .signed()
            )
            .err()
            .as_deref(),
            Some("version 2 is below the minimum 3")
        );
        assert!(
            check(
                &Blob {
                    version: MIN,
                    ..Blob::default()
                }
                .signed()
            )
            .is_ok()
        );
    }

    #[test]
    fn refuses_an_expired_payload() {
        assert_eq!(
            check(
                &Blob {
                    expiry: NOW,
                    ..Blob::default()
                }
                .signed()
            )
            .err()
            .as_deref(),
            Some("expired")
        );
        assert!(
            check(
                &Blob {
                    expiry: NOW + 1,
                    ..Blob::default()
                }
                .signed()
            )
            .is_ok()
        );
        // the high half of the expiry counts
        assert!(
            check(
                &Blob {
                    expiry: (1 << 32) + 1,
                    ..Blob::default()
                }
                .signed()
            )
            .is_ok()
        );
    }

    #[test]
    fn refuses_a_payload_for_another_exe() {
        assert_eq!(
            check(
                &Blob {
                    exe: [8; 32],
                    ..Blob::default()
                }
                .signed()
            )
            .err()
            .as_deref(),
            Some("for another exe")
        );
    }

    /// `init`'s payload path with a test key, on the host's own pages: the 32-bit game runs the same code through `exports::run_payload`.
    #[cfg(windows)]
    mod payload_path {
        use super::*;
        use std::cell::RefCell;

        /// `mov eax, n` and the return of the host's stdcall (32-bit pops the context).
        fn returns(n: u32) -> Vec<u8> {
            let mut code = vec![0xB8];
            code.extend(n.to_le_bytes());
            code.extend(if cfg!(target_arch = "x86") {
                &[0xC2, 4, 0][..]
            } else {
                &[0xC3][..]
            });
            code
        }

        /// The status `run` answers and, in order, what it did: `exe` read, `wipe` done, the report's lines.
        fn start(
            blob: &[u8],
            key: Option<&[u8; 32]>,
            exe: Option<[u8; 32]>,
        ) -> (Option<u32>, Vec<String>) {
            let log = RefCell::new(Vec::new());
            let trust = Trust {
                key,
                min_version: MIN,
                now: NOW,
            };
            let status = run(
                blob,
                &trust,
                || {
                    log.borrow_mut().push("exe".to_owned());
                    exe
                },
                || log.borrow_mut().push("wipe".to_owned()),
                &crate::tag::context(0, 0),
                &mut |line| log.borrow_mut().push(crate::block::line("payload", line)),
            );
            (status, log.into_inner())
        }

        fn blob_of(code: Vec<u8>, entry: usize) -> Blob {
            Blob {
                code,
                entry: entry as u32,
                ..Blob::default()
            }
        }

        #[test]
        fn runs_a_signed_payload_at_its_entry() {
            let first = returns(1);
            let code = [first.clone(), returns(0)].concat();
            let blob = blob_of(code, first.len()).signed();
            assert_eq!(
                start(&blob, Some(&key()), Some(EXE)),
                (
                    None,
                    vec!["exe".into(), "wipe".into(), "payload\ta\t\n".into()]
                )
            );
        }

        #[test]
        fn ends_the_start_when_the_payload_finds_the_game_changed() {
            let blob = blob_of(returns(1), 0).signed();
            let (status, log) = start(&blob, Some(&key()), Some(EXE));
            assert_eq!(status, Some(5));
            assert_eq!(log, ["exe", "wipe"]);
        }

        #[test]
        fn skips_a_payload_that_does_not_start() {
            let blob = blob_of(returns(7), 0).signed();
            assert_eq!(
                start(&blob, Some(&key()), Some(EXE)),
                (
                    None,
                    vec![
                        "exe".into(),
                        "wipe".into(),
                        "payload\tn\tthe payload did not start (code 7)\n".into()
                    ]
                )
            );
        }

        #[test]
        fn runs_nothing_it_refuses() {
            // code that would end the start when run
            let tamper = returns(1);
            let mut changed = blob_of(tamper.clone(), 0).signed();
            changed[60] ^= 1;
            let other_signer = seal(
                blob_of(tamper.clone(), 0).unsigned(),
                &SigningKey::from_bytes(&[43; 32]),
            );
            let signed = blob_of(tamper, 0).signed();
            let cases = [
                ("changed", changed, Some(key()), Some(EXE), "bad signature"),
                (
                    "other signer",
                    other_signer,
                    Some(key()),
                    Some(EXE),
                    "bad signature",
                ),
                (
                    "other exe",
                    signed.clone(),
                    Some(key()),
                    Some([8; 32]),
                    "for another exe",
                ),
                (
                    "exe unreadable",
                    signed,
                    Some(key()),
                    None,
                    "the exe could not be read",
                ),
            ];
            for (case, blob, key, exe, why) in cases {
                let (status, log) = start(&blob, key.as_ref(), exe);
                assert_eq!(status, None, "{case}");
                assert_eq!(log[1], "wipe", "{case}");
                assert_eq!(log[2], format!("payload\tn\t{why}\n"), "{case}");
            }
        }

        #[test]
        fn reads_no_exe_without_a_key() {
            let blob = blob_of(returns(1), 0).signed();
            assert_eq!(
                start(&blob, None, Some(EXE)),
                (
                    None,
                    vec![
                        "wipe".into(),
                        "payload\tn\tno payload key is built in\n".into()
                    ]
                )
            );
        }
    }

    #[test]
    fn tells_the_first_reason() {
        let all_wrong = Blob {
            version: 1,
            expiry: 1,
            exe: [8; 32],
            ..Blob::default()
        };
        let mut tampered = all_wrong.signed();
        tampered[61] ^= 1;
        assert_eq!(check(&tampered).err().as_deref(), Some("bad signature"));
        assert_eq!(
            check(&all_wrong.signed()).err().as_deref(),
            Some("version 1 is below the minimum 3")
        );
        assert_eq!(
            check(
                &Blob {
                    version: 5,
                    ..all_wrong
                }
                .signed()
            )
            .err()
            .as_deref(),
            Some("expired")
        );
    }
}
