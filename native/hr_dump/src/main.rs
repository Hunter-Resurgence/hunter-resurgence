//! Writes the dump of a game whose window does not respond (the launcher's hang record, docs/launcher.md): `hr_dump <pid> <file>`, and prints the
//! milliseconds the write took (the game's threads are stopped for most of that time). The threads' stacks and the module list, no heap; of the
//! module paths only the names (`FLAGS`), and of the stacks only what a stack trace needs: the addresses into modules and stacks (`scrub`).
//! 32-bit like the game: a dump a 64-bit process writes of it holds the stacks of the layer that runs it, not the game's own.

#[cfg(windows)]
mod dump {
    use std::fs::File;
    use std::io;
    use std::os::windows::io::AsRawHandle;
    use std::path::Path;
    use std::ptr::null;
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::Diagnostics::Debug::{
        MINIDUMP_TYPE, MiniDumpFilterModulePaths, MiniDumpNormal, MiniDumpWithThreadInfo,
        MiniDumpWriteDump,
    };
    use windows_sys::Win32::System::Threading::{
        OpenProcess, PROCESS_QUERY_INFORMATION, PROCESS_VM_READ,
    };

    /// Stacks and modules (`Normal`), module paths cut to the file name (`FilterModulePaths`: they hold the Windows user name), and each thread's
    /// times (`WithThreadInfo`). Windows' own stack filter (`MiniDumpFilterMemory`) leaves the text on the stacks, so `scrub` does that part.
    pub const FLAGS: MINIDUMP_TYPE =
        MiniDumpNormal | MiniDumpFilterModulePaths | MiniDumpWithThreadInfo;

    const THREADS: u32 = 3;
    const MODULES: u32 = 4;
    const MEMORY: u32 = 5;

    /// Zeroes every word of the dump's memory outside the modules' images that is no address into a module or a stack: what a stack trace
    /// walks (return addresses, frame pointers) stays, every text and every other value goes. `None`: not a dump this reads, nothing to keep.
    pub fn scrub(dump: &mut [u8]) -> Option<()> {
        const WORD: usize = size_of::<usize>();
        let u32_at =
            |d: &[u8], at: usize| Some(u32::from_le_bytes(d.get(at..at + 4)?.try_into().ok()?));
        let u64_at =
            |d: &[u8], at: usize| Some(u64::from_le_bytes(d.get(at..at + 8)?.try_into().ok()?));
        if dump.get(..4)? != b"MDMP" {
            return None;
        }
        let (streams, directory) = (u32_at(dump, 8)? as usize, u32_at(dump, 12)? as usize);
        // the entries of a list stream: a count, then entries of `size` bytes each (the list may be padded after the count)
        let list = |kind: u32, size: usize| -> Option<Vec<usize>> {
            for i in 0..streams {
                let entry = directory + i * 12;
                if u32_at(dump, entry)? == kind {
                    let (bytes, at) = (
                        u32_at(dump, entry + 4)? as usize,
                        u32_at(dump, entry + 8)? as usize,
                    );
                    let count = u32_at(dump, at)? as usize;
                    let first = at + bytes.checked_sub(count.checked_mul(size)?)?;
                    return Some((0..count).map(|n| first + n * size).collect());
                }
            }
            None
        };
        // (start in the process, bytes, place in the file)
        let range = |at: usize| {
            Some((
                u64_at(dump, at)?,
                u32_at(dump, at + 8)? as usize,
                u32_at(dump, at + 12)? as usize,
            ))
        };
        let modules = list(MODULES, 108)?
            .into_iter()
            .map(|m| Some((u64_at(dump, m)?, u64::from(u32_at(dump, m + 8)?))))
            .collect::<Option<Vec<_>>>()?;
        let stacks = list(THREADS, 48)?
            .into_iter()
            .map(|t| range(t + 24))
            .collect::<Option<Vec<_>>>()?;
        let memory = list(MEMORY, 16)?
            .into_iter()
            .map(range)
            .collect::<Option<Vec<_>>>()?;
        let within = |v: u64, start: u64, size: u64| v >= start && v - start < size;
        for &(start, size, at) in stacks.iter().chain(&memory) {
            // no bytes in the file (Windows lists the stack of a suspended thread with place 0), or code of a module
            if at == 0 || modules.iter().any(|&(base, len)| within(start, base, len)) {
                continue;
            }
            let bytes = dump.get_mut(at..at.checked_add(size)?)?;
            // by the address in the process: a range that does not start on a word keeps no part of one
            let skew = (start.wrapping_neg() as usize % WORD).min(size);
            let (head, words) = bytes.split_at_mut(skew);
            head.fill(0);
            for word in words.chunks_mut(WORD) {
                let value = <[u8; WORD]>::try_from(&*word)
                    .ok()
                    .map(|w| usize::from_le_bytes(w) as u64);
                let address = value.is_some_and(|v| {
                    modules.iter().any(|&(base, len)| within(v, base, len))
                        || stacks.iter().any(|&(s, len, _)| within(v, s, len as u64))
                });
                if !address {
                    word.fill(0);
                }
            }
        }
        Some(())
    }

    /// The dump of process `pid` in `path`, which exists only when it is complete (written as `<path>.part` first).
    pub fn write(pid: u32, path: &Path, flags: MINIDUMP_TYPE) -> io::Result<()> {
        let part = path.with_extension("part");
        // SAFETY: no preconditions; the handle is closed below.
        let process = unsafe { OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, 0, pid) };
        if process.is_null() {
            return Err(io::Error::last_os_error());
        }
        let written = File::create(&part).and_then(|file| {
            // SAFETY: both handles are open, and the optional parameters are null.
            let ok = unsafe {
                MiniDumpWriteDump(
                    process,
                    pid,
                    file.as_raw_handle().cast(),
                    flags,
                    null(),
                    null(),
                    null(),
                )
            };
            if ok == 0 {
                Err(io::Error::last_os_error())
            } else {
                Ok(())
            }
        });
        // SAFETY: the handle opened above.
        unsafe { CloseHandle(process) };
        // only a scrubbed dump gets the name the launcher looks for
        let done = written
            .and_then(|()| {
                let mut dump = std::fs::read(&part)?;
                if flags == FLAGS {
                    scrub(&mut dump).ok_or(io::ErrorKind::InvalidData)?;
                }
                std::fs::write(&part, dump)
            })
            .and_then(|()| std::fs::rename(&part, path));
        if done.is_err() {
            let _ = std::fs::remove_file(&part);
        }
        done
    }
}

#[cfg(windows)]
fn main() -> std::process::ExitCode {
    use std::process::ExitCode;

    let mut args = std::env::args_os().skip(1);
    let (Some(pid), Some(path)) = (
        args.next().and_then(|a| a.to_str()?.parse::<u32>().ok()),
        args.next(),
    ) else {
        eprintln!("usage: hr_dump <pid> <file>");
        return ExitCode::from(2);
    };
    let started = std::time::Instant::now();
    match dump::write(pid, path.as_ref(), dump::FLAGS) {
        Ok(()) => {
            println!("{}", started.elapsed().as_millis());
            ExitCode::SUCCESS
        }
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(not(windows))]
fn main() {}

#[cfg(all(test, windows))]
mod tests {
    use super::dump::{FLAGS, write};
    use std::io::{BufRead, BufReader};
    use std::process::{Command, Stdio};
    use windows_sys::Win32::System::Diagnostics::Debug::{MiniDumpNormal, MiniDumpWithFullMemory};

    const SECRET: &str = "HR_DUMP_TEST_SECRET";

    /// The process the test below dumps: it holds the secret on a thread's stack and on the heap, then waits to be ended.
    #[test]
    #[ignore = "the target process of no_secret_of_the_process_is_in_the_dump"]
    fn target() {
        let Ok(secret) = std::env::var(SECRET) else {
            return;
        };
        let mut stack = [0u8; 64];
        stack[..secret.len()].copy_from_slice(secret.as_bytes());
        let heap = secret.repeat(2);
        println!("ready");
        loop {
            std::thread::sleep(std::time::Duration::from_secs(1));
            std::hint::black_box((&stack, &heap));
        }
    }

    fn holds(haystack: &[u8], needle: &str) -> bool {
        let wide: Vec<u8> = needle.encode_utf16().flat_map(u16::to_le_bytes).collect();
        [needle.as_bytes(), &wide]
            .iter()
            .any(|n| haystack.windows(n.len()).any(|w| w == *n))
    }

    /// A dump of one module, one thread and its stack: of the stack's words only the addresses into the module and into the stack stay, the
    /// module's own code is left as it is, and a file that is no dump is refused.
    #[test]
    fn scrub_keeps_only_the_addresses_a_stack_trace_walks() {
        const WORD: usize = size_of::<usize>();
        const MODULE: usize = 0x40_0000;
        const STACK: usize = 0x10_0000;
        let text = usize::from_le_bytes([b'k'; WORD]);
        let stack = [MODULE + 0x123, text, STACK + WORD, 42, MODULE + 0x1000];
        let stack_bytes: Vec<u8> = stack.iter().flat_map(|w| w.to_le_bytes()).collect();
        let code = [0x6au8; 16];
        // header, directory of 3, module list, thread list, memory list, then the stack and the code
        let (modules, threads, memory) = (68usize, 68 + 112, 68 + 112 + 100);
        let stack_at = memory + 36;
        let code_at = stack_at + stack_bytes.len();
        let mut dump = vec![0u8; code_at + code.len()];
        let mut put = |at: usize, bytes: &[u8]| dump[at..at + bytes.len()].copy_from_slice(bytes);
        let d = |v: usize| u32::try_from(v).unwrap().to_le_bytes();
        let q = |v: usize| (v as u64).to_le_bytes();
        put(0, b"MDMP");
        put(8, &d(3));
        put(12, &d(32));
        for (i, (kind, size, at)) in [(4, 112, modules), (3, 100, threads), (5, 36, memory)]
            .into_iter()
            .enumerate()
        {
            put(32 + i * 12, &d(kind));
            put(32 + i * 12 + 4, &d(size));
            put(32 + i * 12 + 8, &d(at));
        }
        put(modules, &d(1));
        put(modules + 4, &q(MODULE));
        put(modules + 12, &d(0x1000));
        put(threads, &d(2));
        for (at, start, size, place) in [
            // the second thread's stack is listed without bytes in the file: the header must not be taken for it
            (threads + 4 + 48 + 24, STACK + 0x8000, 0x200, 0),
            (threads + 4 + 24, STACK, stack_bytes.len(), stack_at),
            (memory + 4, STACK, stack_bytes.len(), stack_at),
            (memory + 20, MODULE + 0x100, code.len(), code_at),
        ] {
            put(at, &q(start));
            put(at + 8, &d(size));
            put(at + 12, &d(place));
        }
        put(stack_at, &stack_bytes);
        put(code_at, &code);
        super::dump::scrub(&mut dump).unwrap();
        assert_eq!(&dump[..4], b"MDMP");
        let kept: Vec<usize> = dump[stack_at..code_at]
            .chunks(WORD)
            .map(|w| usize::from_le_bytes(w.try_into().unwrap()))
            .collect();
        assert_eq!(kept, [MODULE + 0x123, 0, STACK + WORD, 0, 0]);
        assert_eq!(dump[code_at..], code);
        assert!(super::dump::scrub(&mut b"PK\x03\x04 not a dump".to_vec()).is_none());
    }

    /// What the flags promise: the value on the stack is found without the filter, so the search sees it, and no copy of it (stack, heap,
    /// environment) is in the dump the helper writes.
    #[test]
    fn no_secret_of_the_process_is_in_the_dump() {
        // built here, so that no image holds the text
        let secret = format!("eyJ-{}-hr-dump-secret", std::process::id());
        let mut child = Command::new(std::env::current_exe().unwrap())
            .args([
                "--exact",
                "tests::target",
                "--ignored",
                "--nocapture",
                "--test-threads=1",
            ])
            .env(SECRET, &secret)
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let ready = BufReader::new(child.stdout.take().unwrap())
            .lines()
            .any(|l| l.unwrap().ends_with("ready"));
        let dir = std::env::temp_dir().join(format!("hr-dump-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let read = |flags| {
            let path = dir.join("test.dmp");
            write(child.id(), &path, flags).map(|()| std::fs::read(&path).unwrap())
        };
        let full = read(MiniDumpWithFullMemory);
        let stacks = read(MiniDumpNormal);
        let ours = read(FLAGS);
        let _ = child.kill();
        let _ = child.wait();
        let _ = std::fs::remove_dir_all(&dir);
        assert!(ready);
        let (full, stacks, ours) = (full.unwrap(), stacks.unwrap(), ours.unwrap());
        assert!(holds(&full, &secret));
        assert!(holds(&stacks, &secret), "the secret is on no stack");
        assert!(!holds(&ours, &secret));
        assert!(ours.starts_with(b"MDMP") && ours.len() < full.len() / 4);
        // the module list names the exe without its folder
        let exe = std::env::current_exe().unwrap();
        let folder = exe.parent().unwrap().to_str().unwrap().to_owned();
        assert!(holds(&stacks, &folder));
        assert!(!holds(&ours, &folder));
        assert!(holds(&ours, exe.file_name().unwrap().to_str().unwrap()));
    }
}
