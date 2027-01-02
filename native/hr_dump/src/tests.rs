//! 32-bit, as the shipped exe: `cargo test -p hr_dump --target i686-pc-windows-msvc`.

use super::clean::{Call, call_before, fill_stacks, rebuild};
use super::dump::{FLAGS, Target, write};
use super::refused;
use std::arch::asm;
use std::fs::OpenOptions;
use std::hint::black_box;
use std::io::{BufRead, BufReader};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use std::process::{Command, Stdio};
use std::sync::mpsc;
use std::time::Duration;
use windows_sys::Win32::Storage::FileSystem::{
    FILE_FLAG_BACKUP_SEMANTICS, FILE_NOTIFY_CHANGE_FILE_NAME, ReadDirectoryChangesW,
};
use windows_sys::Win32::System::Diagnostics::Debug::MiniDumpWithFullMemory;
use windows_sys::Win32::System::Threading::GetCurrentThreadId;

const PID: &str = "HR_DUMP_TEST_PID";

/// Invented texts of the kinds a game holds: a user's path, a token and chat lines in three scripts.
fn secrets(salt: &str) -> [String; 4] {
    [
        r"C:\Users\Zqxvj Wkpfy\Saved\ticket.cfg".to_string(),
        format!("eyJhbGciOiJIUzI1NiJ9.Qzkvw{salt}.Xjpfq"),
        "Встретимся у старой мельницы после заката".to_string(),
        "这是玩家的秘密聊天内容请不要告诉任何人".to_string(),
    ]
}

fn utf16(text: &str) -> Vec<u8> {
    text.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

/// Every text in UTF-8 (ASCII where it is ASCII) and UTF-16.
fn encodings(salt: &str) -> Vec<Vec<u8>> {
    secrets(salt)
        .iter()
        .flat_map(|s| [s.as_bytes().to_vec(), utf16(s)])
        .collect()
}

/// The first run of 4 characters of a secret that `dump` holds, in either encoding.
fn found(dump: &[u8], salt: &str) -> Option<String> {
    for secret in secrets(salt) {
        let chars: Vec<char> = secret.chars().collect();
        for run in chars.windows(4) {
            let run: String = run.iter().collect();
            for needle in [run.as_bytes().to_vec(), utf16(&run)] {
                if dump.windows(needle.len()).any(|w| w == needle) {
                    return Some(run);
                }
            }
        }
    }
    None
}

/// A stack frame full of the texts, at every offset within a word.
#[inline(never)]
fn with_texts_on_the_stack(salt: &str, then: &dyn Fn()) {
    let mut stack = [0u8; 4096];
    let mut at = 1;
    for text in encodings(salt) {
        for skew in 0..4 {
            stack[at + skew..][..text.len()].copy_from_slice(&text);
            at += text.len() + skew + 1;
        }
    }
    black_box(&mut stack);
    then();
    black_box(&stack);
}

#[inline(never)]
fn known_outer(ready: &dyn Fn()) {
    known_middle(ready);
    black_box(1);
}

#[inline(never)]
fn known_middle(ready: &dyn Fn()) {
    known_inner(ready);
    black_box(2);
}

#[inline(never)]
fn known_inner(ready: &dyn Fn()) {
    ready();
    std::thread::sleep(Duration::from_secs(120));
    black_box(3);
}

/// Loads the bytes into the vector and general registers and keeps the thread busy with them.
fn spin_with(bytes: &[u8; 144], loaded: &mpsc::Sender<()>) -> ! {
    loaded.send(()).unwrap();
    // SAFETY: reads 144 bytes of `bytes`, then loops.
    unsafe {
        asm!(
            // optimized code keeps data in ebp too
            "mov ebp, [eax]",
            "movdqu xmm0, [eax]",
            "movdqu xmm1, [eax + 16]",
            "movdqu xmm2, [eax + 32]",
            "movdqu xmm3, [eax + 48]",
            "movdqu xmm4, [eax + 64]",
            "movdqu xmm5, [eax + 80]",
            "movdqu xmm6, [eax + 96]",
            "movdqu xmm7, [eax + 112]",
            "mov ecx, [eax + 132]",
            "mov edx, [eax + 136]",
            "mov edi, [eax + 140]",
            "mov eax, [eax + 128]",
            "2:",
            "pause",
            "jmp 2b",
            in("eax") bytes.as_ptr(),
            options(noreturn),
        )
    }
}

/// The process the test below dumps: the texts on stacks, on the heap, in registers, in a thread's name, the environment and the command line.
#[test]
#[ignore = "the target process of nothing_of_the_process_but_its_trace_is_in_the_dump"]
fn target() {
    let Ok(salt) = std::env::var(PID) else {
        return;
    };
    let heap = secrets(&salt).join(" ");
    let (loaded, wait) = mpsc::channel();
    let busy = (salt.clone(), loaded.clone());
    std::thread::Builder::new()
        .name(secrets(&salt)[2].clone())
        .spawn(move || {
            let (salt, loaded) = busy;
            let mut registers = [0u8; 144];
            let text: Vec<u8> = encodings(&salt).concat();
            registers.copy_from_slice(&text[..144]);
            with_texts_on_the_stack(&salt, &|| spin_with(&registers, &loaded));
        })
        .unwrap();
    let known = salt.clone();
    std::thread::spawn(move || {
        with_texts_on_the_stack(&known, &|| {
            known_outer(&|| {
                // SAFETY: no preconditions.
                println!(
                    "\nthread {} {} {} {}",
                    unsafe { GetCurrentThreadId() },
                    known_outer as fn(&dyn Fn()) as usize,
                    known_middle as fn(&dyn Fn()) as usize,
                    known_inner as fn(&dyn Fn()) as usize
                );
                loaded.send(()).unwrap();
            })
        })
    });
    wait.recv().unwrap();
    wait.recv().unwrap();
    println!("ready");
    std::thread::sleep(Duration::from_secs(120));
    black_box(&heap);
}

fn u32_at(dump: &[u8], at: usize) -> usize {
    u32::from_le_bytes(dump[at..at + 4].try_into().unwrap()) as usize
}

fn stream(dump: &[u8], kind: usize) -> usize {
    (0..u32_at(dump, 8))
        .map(|i| u32_at(dump, 12) + i * 12)
        .find(|&e| u32_at(dump, e) == kind)
        .map(|e| u32_at(dump, e + 8))
        .unwrap()
}

/// The words of thread `id`'s stack in the dump that are not zero.
fn kept_words(dump: &[u8], id: usize) -> Vec<usize> {
    let list = stream(dump, 3);
    let thread = (0..u32_at(dump, list))
        .map(|i| list + 4 + i * 48)
        .find(|&t| u32_at(dump, t) == id)
        .unwrap();
    let (size, at) = (u32_at(dump, thread + 32), u32_at(dump, thread + 36));
    dump[at..at + size]
        .as_chunks::<4>()
        .0
        .iter()
        .map(|w| u32::from_le_bytes(*w) as usize)
        .filter(|&w| w != 0)
        .collect()
}

/// The names of the files created or renamed in `dir` while `act` runs, as Windows reports them.
fn files_made_by<T>(dir: &Path, act: impl FnOnce() -> T) -> (T, Vec<String>) {
    let folder = OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(dir)
        .unwrap();
    let (seen, names) = mpsc::channel();
    std::thread::spawn(move || {
        let mut buffer = [0u32; 16 * 1024];
        loop {
            let mut got = 0;
            // SAFETY: the folder is open and the buffer has the given size.
            let ok = unsafe {
                ReadDirectoryChangesW(
                    folder.as_raw_handle(),
                    buffer.as_mut_ptr().cast(),
                    size_of_val(&buffer) as u32,
                    0,
                    FILE_NOTIFY_CHANGE_FILE_NAME,
                    &mut got,
                    std::ptr::null_mut(),
                    None,
                )
            };
            assert!(ok != 0 && got > 0);
            let mut at = 0;
            loop {
                // an entry: offset of the next one, action, length of the name in bytes, the name
                let (next, length) = (buffer[at] as usize, buffer[at + 2] as usize);
                let name: Vec<u16> = buffer[at + 3..]
                    .iter()
                    .flat_map(|w| [*w as u16, (*w >> 16) as u16])
                    .take(length / 2)
                    .collect();
                let name = String::from_utf16_lossy(&name);
                let end = name == "end";
                if seen.send(name).is_err() || end {
                    return;
                }
                if next == 0 {
                    break;
                }
                at += next / 4;
            }
        }
    });
    // the watch counts from the first read on: make a file until it is reported
    let start = dir.join("start");
    while names.recv_timeout(Duration::from_millis(20)).is_err() {
        let _ = std::fs::remove_file(&start);
        std::fs::write(&start, []).unwrap();
    }
    let result = act();
    std::fs::write(dir.join("end"), []).unwrap();
    let made = names
        .iter()
        .take_while(|n| n != "end")
        .filter(|n| n != "start")
        .collect();
    let _ = std::fs::remove_file(&start);
    let _ = std::fs::remove_file(dir.join("end"));
    (result, made)
}

/// Many starts, as Windows puts the modules and stacks elsewhere each time. No run of 4 characters of the texts is anywhere in the file, and the
/// trace of a thread still names the functions it is in.
#[test]
fn nothing_of_the_process_but_its_trace_is_in_the_dump() {
    let dir = std::env::temp_dir().join(format!("hr-dump-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    for start in 0..16 {
        // made here, so that no image holds the token
        let salt = format!("{}n{start}", std::process::id());
        let mut child = Command::new(std::env::current_exe().unwrap())
            .args(["--exact", "--ignored", "--nocapture", "--test-threads=1"])
            .arg("tests::target")
            // a second filter that matches nothing: it is on the command line only
            .arg(secrets(&salt)[1].clone())
            .env(PID, &salt)
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let mut lines = BufReader::new(child.stdout.take().unwrap()).lines();
        let mut known = Vec::new();
        for line in lines.by_ref().map(Result::unwrap) {
            if let Some(numbers) = line.strip_prefix("thread ") {
                known = numbers
                    .split(' ')
                    .map(|n| n.parse::<usize>().unwrap())
                    .collect();
            } else if line.ends_with("ready") {
                break;
            }
        }
        std::thread::sleep(Duration::from_millis(50));
        let path = dir.join("test.dmp");
        let full = (start == 0).then(|| {
            let target = Target::open(child.id()).unwrap();
            let full = target.raw(MiniDumpWithFullMemory).unwrap().0;
            let (stacks, snapshot) = target.raw(FLAGS).unwrap();
            (full, stacks, snapshot)
        });
        let (written, files) =
            files_made_by(&dir, || write(&Target::open(child.id()).unwrap(), &path));
        let _ = child.kill();
        let _ = child.wait();
        written.unwrap();
        // Windows' own dump is in no file, not even for a moment
        let made: Vec<_> = files
            .iter()
            .filter(|f| !["test.part", "test.dmp"].contains(&f.as_str()))
            .collect();
        assert!(made.is_empty() && !files.is_empty(), "{files:?}");
        let dump = std::fs::read(&path).unwrap();
        // the search does find the texts where they are
        if let Some((full, stacks, snapshot)) = full {
            // the process has ended by now: the snapshot still knows what of its stacks is code
            let late = rebuild(&stacks, &mut |word| snapshot.is_return(word)).unwrap();
            assert!(!kept_words(&late, known[0]).is_empty());
            assert!(found(&full, &salt).is_some());
            assert!(
                found(&stacks, &salt).is_some(),
                "no text on a stack of Windows' own dump"
            );
        }
        assert_eq!(found(&dump, &salt), None, "start {start}");
        assert_eq!(known.len(), 4);
        let words = kept_words(&dump, known[0]);
        for function in &known[1..] {
            assert!(
                words.iter().any(|&w| w > *function && w < function + 0x200),
                "start {start}: no return address into the function at {function}; {known:?} {words:x?}"
            );
        }
    }
    std::fs::remove_dir_all(&dir).unwrap();
}

#[test]
fn only_a_call_makes_a_return_address() {
    let call = |code: &[u8]| {
        let mut before = [0x90u8; 7];
        before[7 - code.len()..].copy_from_slice(code);
        call_before(&before)
    };
    assert_eq!(
        call(&[0xe8, 0xfc, 0xff, 0xff, 0xff]),
        Some(Call::Relative(-4))
    );
    for indirect in [
        &[0xff, 0xd0][..],               // call eax
        &[0xff, 0x12],                   // call [edx]
        &[0xff, 0x14, 0x24],             // call [esp]
        &[0xff, 0x50, 0x08],             // call [eax+8]
        &[0xff, 0x54, 0x24, 0x04],       // call [esp+4]
        &[0xff, 0x15, 1, 2, 3, 4],       // call [address]
        &[0xff, 0x90, 1, 2, 3, 4],       // call [eax+offset]
        &[0xff, 0x14, 0x85, 1, 2, 3, 4], // call [eax*4+address]
    ] {
        assert_eq!(call(indirect), Some(Call::Indirect), "{indirect:02x?}");
    }
    for other in [
        &[0xff, 0xe0][..],
        &[0xff, 0x75, 0x08],
        &[0x89, 0x45, 0xfc],
        &[0xff, 0x15, 1, 2],
    ] {
        assert_eq!(call(other), None, "{other:02x?}");
    }
}

/// A made-up dump of an x86 process: a module and its symbol file in a user's folder, a thread with the given stack words and registers, a
/// thread whose registers are missing, and a stream that is not needed.
fn made_up(stack: &[u32], ebp: u32) -> Vec<u8> {
    let mut raw = vec![0u8; 2600];
    let mut put = |at: usize, value: u32| raw[at..at + 4].copy_from_slice(&value.to_le_bytes());
    put(0, u32::from_le_bytes(*b"MDMP"));
    put(8, 4);
    put(12, 32);
    for (i, (kind, size, at)) in [(7, 56, 100), (4, 112, 2000), (3, 100, 300), (15, 8, 1900)]
        .into_iter()
        .enumerate()
    {
        put(32 + i * 12, kind);
        put(32 + i * 12 + 4, size);
        put(32 + i * 12 + 8, at);
    }
    put(300, 2);
    put(304, 77); // thread id
    put(304 + 24, 0x10_0000);
    put(304 + 32, stack.len() as u32 * 4);
    put(304 + 36, 400);
    put(304 + 40, 1000);
    put(304 + 44, 500);
    put(352, 78); // its context is cut short
    put(352 + 40, 16);
    put(352 + 44, 500);
    for (i, &word) in stack.iter().enumerate() {
        put(400 + i * 4, word);
    }
    for at in (500..1500).step_by(4) {
        put(at, 0x5858_5858);
    }
    put(500 + 180, ebp);
    put(1900, 0x5959_5959);
    put(2000, 1); // one module
    put(2004 + 20, 2200); // its name
    put(2004 + 76, 24 + 40); // its symbol record
    put(2004 + 80, 2400);
    let name = utf16(r"C:\Users\Zqxvj Wkpfy\Games/mod\client.exe");
    put(2200, name.len() as u32);
    raw[2204..2204 + name.len()].copy_from_slice(&name);
    raw[2400..2404].copy_from_slice(b"RSDS");
    let pdb = b"C:\\Users\\Zqxvj Wkpfy\\build/client.pdb";
    raw[2424..2424 + pdb.len()].copy_from_slice(pdb);
    raw
}

#[test]
fn a_thread_listed_without_a_stack_gets_one_only_with_its_registers() {
    const POINTER: u32 = (2 << 20) + 4;
    let mut raw = made_up(&[0; 6], 0);
    let mut put = |at: usize, value: u32| raw[at..at + 4].copy_from_slice(&value.to_le_bytes());
    put(304 + 32, 0); // the first thread's stack is not listed; the second has none and its context is cut short
    put(500 + 196, POINTER); // esp
    let untouched = raw.clone();
    let mut asked = Vec::new();
    fill_stacks(&mut raw, &mut |esp| {
        asked.push(esp);
        Some((esp, vec![1, 2, 3, 4]))
    });
    assert_eq!(asked, [POINTER]);
    assert_eq!(u32_at(&raw, 304 + 24), POINTER as usize);
    assert_eq!(u32_at(&raw, 304 + 32), 4);
    assert_eq!(u32_at(&raw, 304 + 36), untouched.len());
    assert_eq!(raw[untouched.len()..], [1, 2, 3, 4]);
    assert_eq!(raw[352..400], untouched[352..400]);

    // no context at all: nothing is asked
    let mut none = untouched.clone();
    none[304 + 40..304 + 48].fill(0);
    fill_stacks(&mut none, &mut |_| panic!("a stack without registers"));
}

#[test]
fn modules_and_symbol_files_keep_their_name_without_the_folder() {
    let out = rebuild(&made_up(&[0; 6], 0), &mut |_| false).unwrap();
    let module = stream(&out, 4) + 4;
    let name = u32_at(&out, module + 20);
    assert_eq!(out[name + 4..][..u32_at(&out, name)], utf16("client.exe"));
    let record = &out[u32_at(&out, module + 80)..][..u32_at(&out, module + 76)];
    assert_eq!(&record[24..], b"client.pdb\0");
    for folder in ["Users", "Zqxvj", "Games", "build"] {
        assert!(!out.windows(folder.len()).any(|w| w == folder.as_bytes()));
        assert!(!out.windows(2 * folder.len()).any(|w| w == utf16(folder)));
    }
}

/// Whatever is a return address is kept, unless it reads as text, as two UTF-16 letters do in a large exe; the registers that hold data are
/// zeroed, and streams that are not needed are not carried over. The known rest: one word of another script that equals a return address stays.
#[test]
fn only_the_return_addresses_and_the_registers_a_trace_needs_are_carried_over() {
    let text = u32::from(b'A') | u32::from(b'b') << 16;
    let cyrillic = 0x043f_0440;
    let chinese = 0x7684_4eba;
    let stack = [
        0x7790_1234,
        text,
        cyrillic,
        0x6362_6120,
        0x0012_f000,
        chinese,
    ];
    let is_return = |w: u32| [0x7790_1234, text, cyrillic, 0x6362_6120, chinese].contains(&w);
    let out = rebuild(&made_up(&stack, 0x5858_5858), &mut |w| is_return(w)).unwrap();
    assert_eq!(u32_at(&out, 8), 4);
    assert_eq!(kept_words(&out, 77), [0x7790_1234, chinese as usize]);
    let thread = stream(&out, 3) + 4;
    let context = &out[u32_at(&out, thread + 44)..][..u32_at(&out, thread + 40)];
    for (at, word) in context.as_chunks::<4>().0.iter().enumerate().skip(1) {
        let kept = (140..156).contains(&(at * 4)) || (184..204).contains(&(at * 4));
        assert_eq!(word == b"XXXX", kept, "offset {}", at * 4);
    }
    assert!(!out.windows(4).any(|w| w == b"YYYY"));
    // the other thread is listed, without registers
    assert_eq!(u32_at(&out, thread + 48), 78);
    assert_eq!(u32_at(&out, thread + 48 + 40), 0);
}

#[test]
fn ebp_is_kept_only_as_an_address_in_the_stack() {
    for (ebp, kept) in [(0x10_0008, 0x10_0008), (0x10_0018, 0), (0x0f_fffc, 0)] {
        let out = rebuild(&made_up(&[0; 6], ebp), &mut |_| false).unwrap();
        let context = u32_at(&out, stream(&out, 3) + 4 + 44);
        assert_eq!(u32_at(&out, context + 180), kept, "{ebp:x}");
    }
}

#[test]
fn what_is_not_an_x86_dump_is_not_read() {
    let mut x64 = made_up(&[0; 6], 0);
    x64[100] = 9; // PROCESSOR_ARCHITECTURE_AMD64
    assert!(rebuild(&x64, &mut |_| true).is_none());
    assert!(rebuild(b"PK\x03\x04 not a dump", &mut |_| true).is_none());
}

#[test]
fn the_games_note_about_a_refused_read_keeps_its_numbers_and_the_files_name_only() {
    let note = |text: &[u8]| {
        let mut stack = b"Zqxvj\0\xAA\xAAReadFileEx Failed: Error=".to_vec();
        stack.extend_from_slice(text);
        stack.extend_from_slice(b"\0eyJhbGciOiJIUzI1NiJ9.Qzkvw");
        refused::read(&stack)
    };
    assert_eq!(
        note(b"0x57 (87), File=C:\\Users\\Zqxvj, Offset=\xC4\\archives/pc3.arc, Offset=4294967295, Size=2048"),
        Some("ReadFileEx Failed: Error=0x57 (87), File=pc3.arc, Offset=4294967295, Size=2048".into())
    );
    assert_eq!(
        note(b"0x57 (87), File=pack\xE9.arc, Offset=1, Size=2"),
        Some("ReadFileEx Failed: Error=0x57 (87), File=pack?.arc, Offset=1, Size=2".into())
    );
    // the start of a note that something else was written over, and numbers that do not agree
    for broken in [
        &b"0x57 (87), File=pc3.arc, Offset=1"[..],
        b"0x57 (87), File=pc3.arc, Offset=1, Size=2 Zqxvj",
        b"0x57 (88), File=pc3.arc, Offset=1, Size=2",
        b"0x57 (87), Zqxvj=pc3.arc, Offset=1, Size=2",
    ] {
        assert_eq!(note(broken), None);
    }
    assert_eq!(refused::read(b"ReadFileEx Failed: Error=0x57 (87)"), None);
    assert_eq!(refused::read(b"Zqxvj"), None);
}

#[test]
fn a_read_that_failed_later_gives_its_error_number() {
    let note = |text: &str| refused::read(format!("\0{text}\0").as_bytes());
    let text = "AsyncFile Read Failed: Error Code=0x26 (38). File=Valid Handle";
    assert_eq!(note(text), Some(text.into()));
    assert_eq!(note(&text.replace("Valid Handle", "Zqxvj")), None);
}
