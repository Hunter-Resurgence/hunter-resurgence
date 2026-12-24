//! 32-bit, as the shipped exe: `cargo test -p hr_dump --target i686-pc-windows-msvc`.

use super::clean::{Call, call_before, rebuild};
use super::dump::{FLAGS, Target, write};
use std::arch::asm;
use std::hint::black_box;
use std::io::{BufRead, BufReader};
use std::process::{Command, Stdio};
use std::sync::mpsc;
use std::time::Duration;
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
            (
                target
                    .raw(&dir.join("full.raw"), MiniDumpWithFullMemory)
                    .unwrap(),
                target.raw(&dir.join("stacks.raw"), FLAGS).unwrap(),
            )
        });
        let written = write(child.id(), &path);
        let _ = child.kill();
        let _ = child.wait();
        written.unwrap();
        let dump = std::fs::read(&path).unwrap();
        // the search does find the texts where they are
        if let Some((full, stacks)) = full {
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
        assert!(!dir.join("test.raw").exists() && !dir.join("test.part").exists());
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

/// A made-up dump with a module high and low: whatever is a return address is kept, unless it reads as text, as two UTF-16 letters do in a large
/// exe; the registers that hold data are zeroed, and streams that are not needed are not carried over.
#[test]
fn only_the_return_addresses_and_the_registers_a_trace_needs_are_carried_over() {
    let text = u32::from(b'A') | u32::from(b'b') << 16;
    let cyrillic = 0x043f_0440;
    let stack = [
        0x7790_1234,
        text,
        cyrillic,
        0x6362_6120,
        0x0012_f000,
        0x7790_0001,
    ];
    let is_return = |w: u32| [0x7790_1234, text, cyrillic, 0x6362_6120].contains(&w);
    let mut raw = vec![0u8; 2000];
    let mut put = |at: usize, value: u32| raw[at..at + 4].copy_from_slice(&value.to_le_bytes());
    put(0, u32::from_le_bytes(*b"MDMP"));
    put(8, 4);
    put(12, 32);
    for (i, (kind, size, at)) in [(7, 56, 100), (4, 4, 200), (3, 52, 300), (15, 8, 1900)]
        .into_iter()
        .enumerate()
    {
        put(32 + i * 12, kind);
        put(32 + i * 12 + 4, size);
        put(32 + i * 12 + 8, at);
    }
    put(300, 1);
    put(304, 77); // thread id
    put(304 + 24, 0x10_0000);
    put(304 + 32, 24);
    put(304 + 36, 400);
    put(304 + 40, 1000);
    put(304 + 44, 500);
    for (i, &word) in stack.iter().enumerate() {
        put(400 + i * 4, word);
    }
    for at in (500..1500).step_by(4) {
        put(at, 0x5858_5858);
    }
    put(1900, 0x5959_5959);
    let out = rebuild(&raw, &mut |w| is_return(w)).unwrap();
    assert_eq!(u32_at(&out, 8), 4);
    assert_eq!(kept_words(&out, 77), [0x7790_1234]);
    let thread = stream(&out, 3) + 4;
    let context = &out[u32_at(&out, thread + 44)..][..u32_at(&out, thread + 40)];
    for (at, word) in context.as_chunks::<4>().0.iter().enumerate().skip(1) {
        let kept = (140..156).contains(&(at * 4)) || (180..204).contains(&(at * 4));
        assert_eq!(word == b"XXXX", kept, "offset {}", at * 4);
    }
    assert!(!out.windows(4).any(|w| w == b"YYYY"));
    assert!(rebuild(b"PK\x03\x04 not a dump", &mut |_| true).is_none());
}
