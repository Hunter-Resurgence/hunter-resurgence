//! The window: Windows' own task dialog with a progress bar, and one page per error. A timer reads the work's status, so only this thread touches the window.

use crate::download::{Failure, Phase, Progress};
use crate::texts::fill;
use crate::wide;
use crate::work::{Status, Work};
use crate::{Config, texts::Texts};
use std::cell::{Cell, RefCell};
use std::ptr::{null, null_mut};
use std::sync::Arc;
use std::thread::JoinHandle;
use windows_sys::Win32::Foundation::{HWND, LPARAM, S_FALSE, S_OK, WPARAM};
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::UI::Controls::*;
use windows_sys::Win32::UI::Shell::ShellExecuteW;
use windows_sys::Win32::UI::WindowsAndMessaging::{
    ICON_BIG, ICON_SMALL, IDCANCEL, LoadIconW, SW_SHOWNORMAL, SendMessageW, WM_SETICON,
};

const TITLE: &str = "Hunter Resurgence";
const RETRY: i32 = 100;
const PAGE: i32 = 101;
/// The exe's icon (build.rs).
const ICON: *const u16 = std::ptr::without_provenance(1);
const MB: u64 = 1024 * 1024;
/// The progress bar's steps.
const STEPS: u64 = 1000;

struct Window {
    work: Arc<Work>,
    worker: RefCell<Option<JoinHandle<()>>>,
    /// What the page shows, to change only what is new.
    heading: Cell<&'static str>,
    details: RefCell<String>,
    marquee: Cell<bool>,
}

/// Until the Setup has ended or the player closed the window. The exit code: 0 when the Setup was started.
pub fn show(config: Config) -> i32 {
    let window = Window {
        work: Arc::new(Work::new(config)),
        worker: RefCell::new(None),
        heading: Cell::new(""),
        details: RefCell::new(String::new()),
        marquee: Cell::new(true),
    };
    window.start();
    let page = window.progress_page();
    let shown =
        unsafe { TaskDialogIndirect(&page.config(&window), null_mut(), null_mut(), null_mut()) };

    let started = shown >= 0 && matches!(window.work.status(), Status::Started);
    let worker = window.worker.take();
    // a cancelled download is deleted at once and the program ends, even while a read waits for the network; a running check and the Setup are waited for
    if started || !window.work.clean() {
        let _ = worker.map(JoinHandle::join);
        window.work.clean();
    }
    if started { 0 } else { 1 }
}

impl Window {
    fn texts(&self) -> &'static Texts {
        self.work.config.texts
    }

    fn start(&self) {
        self.work.set(Status::Connecting);
        let work = self.work.clone();
        *self.worker.borrow_mut() = Some(std::thread::spawn(move || work.run()));
    }

    fn progress_page(&self) -> Page {
        let texts = self.texts();
        self.heading.set(texts.connecting);
        // two lines from the start: the window keeps its size when the numbers come
        *self.details.borrow_mut() = " \n ".into();
        self.marquee.set(true);
        Page::new(
            texts.connecting,
            " \n ",
            texts.source,
            Kind::Progress,
            &[(IDCANCEL, texts.cancel)],
        )
    }

    fn error_page(&self, failure: &Failure) -> Page {
        let t = self.texts();
        let hex = |code: &u32| {
            if *code < 0x8000_0000 {
                code.to_string()
            } else {
                format!("0x{code:08X}")
            }
        };
        let (heading, text, code) = match failure {
            Failure::Offline => (t.offline, t.offline_text.into(), None),
            Failure::Unreachable(code) => {
                (t.unreachable, t.unreachable_text.into(), Some(hex(code)))
            }
            Failure::Broken(code) => (t.broken, t.broken_text.into(), Some(hex(code))),
            Failure::DiskFull(bytes) => {
                let drive = std::env::temp_dir()
                    .to_string_lossy()
                    .chars()
                    .take(2)
                    .collect::<String>();
                (
                    t.disk,
                    fill(t.disk_text, &[&bytes.div_ceil(MB).to_string(), &drive]),
                    None,
                )
            }
            Failure::Blocked(code) => (t.blocked, t.blocked_text.into(), Some(hex(code))),
            Failure::Refused(why) => (t.refused, t.refused_text.into(), Some(why.clone())),
        };
        let again = if matches!(failure, Failure::Broken(_)) {
            t.resume
        } else {
            t.retry
        };
        let footer = code.map_or(String::new(), |c| fill(t.code, &[&c]));
        Page::new(
            heading,
            &text,
            &footer,
            Kind::Error,
            &[(RETRY, again), (PAGE, t.page), (IDCANCEL, t.close)],
        )
    }

    /// Brings the progress page up to the work's status.
    fn refresh(&self, hwnd: HWND) {
        let t = self.texts();
        match self.work.status() {
            Status::Connecting => {}
            Status::Downloading(progress) => {
                self.set_heading(hwnd, t.downloading);
                self.set_marquee(hwnd, false);
                let position = progress.received * STEPS / progress.total.max(1);
                send(hwnd, TDM_SET_PROGRESS_BAR_POS, position as usize, 0);
                self.set_details(hwnd, &amount(t, &progress));
            }
            Status::Checking(progress) => {
                self.set_heading(hwnd, t.checking);
                self.set_details(hwnd, &amount(t, &progress));
                self.set_marquee(hwnd, true);
            }
            Status::Starting => {
                self.set_heading(hwnd, t.starting);
                self.set_marquee(hwnd, true);
                send(hwnd, TDM_ENABLE_BUTTON, IDCANCEL as usize, 0);
            }
            Status::Started => {
                send(hwnd, TDM_CLICK_BUTTON, IDCANCEL as usize, 0);
            }
            Status::Failed(failure) => {
                // read once: the page stays until the player chooses
                self.work.set(Status::Connecting);
                self.navigate(hwnd, &self.error_page(&failure));
            }
        }
    }

    fn navigate(&self, hwnd: HWND, page: &Page) {
        let config = page.config(self);
        send(hwnd, TDM_NAVIGATE_PAGE, 0, &raw const config as LPARAM);
    }

    fn set_heading(&self, hwnd: HWND, text: &'static str) {
        if self.heading.replace(text) != text {
            let text = wide(text);
            send(
                hwnd,
                TDM_SET_ELEMENT_TEXT,
                TDE_MAIN_INSTRUCTION as usize,
                text.as_ptr() as LPARAM,
            );
        }
    }

    fn set_details(&self, hwnd: HWND, text: &str) {
        if self.details.replace(text.into()) != text {
            let text = wide(text);
            send(
                hwnd,
                TDM_SET_ELEMENT_TEXT,
                TDE_CONTENT as usize,
                text.as_ptr() as LPARAM,
            );
        }
    }

    fn set_marquee(&self, hwnd: HWND, on: bool) {
        if self.marquee.replace(on) != on {
            send(hwnd, TDM_SET_MARQUEE_PROGRESS_BAR, on as usize, 0);
            if on {
                send(hwnd, TDM_SET_PROGRESS_BAR_MARQUEE, 1, 0);
            } else {
                send(hwnd, TDM_SET_PROGRESS_BAR_RANGE, 0, (STEPS << 16) as LPARAM);
            }
        }
    }

    /// S_OK closes the window, S_FALSE keeps it.
    fn clicked(&self, hwnd: HWND, button: i32) -> i32 {
        match button {
            RETRY => {
                self.start();
                self.navigate(hwnd, &self.progress_page());
                S_FALSE
            }
            PAGE => {
                let (open, page) = (wide("open"), wide(self.work.config.page));
                unsafe {
                    ShellExecuteW(
                        hwnd,
                        open.as_ptr(),
                        page.as_ptr(),
                        null(),
                        null(),
                        SW_SHOWNORMAL,
                    )
                };
                S_FALSE
            }
            // the Setup is being started: this window closes by itself in a moment
            _ if !self.work.gate.pass(Phase::Cancelled)
                && !matches!(self.work.status(), Status::Started) =>
            {
                S_FALSE
            }
            _ => S_OK,
        }
    }
}

/// "Version 0.83.0" and "12 of 82 MB" on two lines; "82 of 82 MB" only when all of it is there.
fn amount(texts: &Texts, progress: &Progress) -> String {
    let version = match &progress.version {
        Some(version) => fill(texts.version, &[version]),
        None => " ".into(),
    };
    let total = progress.total.div_ceil(MB);
    let received = if progress.received == progress.total {
        total
    } else {
        progress.received / MB
    };
    let amount = fill(texts.amount, &[&received.to_string(), &total.to_string()]);
    format!("{version}\n{amount}")
}

#[derive(Clone, Copy, PartialEq)]
enum Kind {
    Progress,
    Error,
}

/// One page's texts, kept as long as Windows reads them.
struct Page {
    title: Vec<u16>,
    heading: Vec<u16>,
    text: Vec<u16>,
    footer: Vec<u16>,
    kind: Kind,
    /// What `buttons` points to: a moved Vec keeps its buffer.
    _labels: Vec<Vec<u16>>,
    buttons: Vec<TASKDIALOG_BUTTON>,
}

impl Page {
    fn new(heading: &str, text: &str, footer: &str, kind: Kind, buttons: &[(i32, &str)]) -> Page {
        let labels: Vec<_> = buttons.iter().map(|(_, label)| wide(label)).collect();
        Page {
            title: wide(TITLE),
            heading: wide(heading),
            text: wide(text),
            footer: wide(footer),
            kind,
            buttons: buttons
                .iter()
                .zip(&labels)
                .map(|((id, _), label)| TASKDIALOG_BUTTON {
                    nButtonID: *id,
                    pszButtonText: label.as_ptr(),
                })
                .collect(),
            _labels: labels,
        }
    }

    fn config(&self, window: &Window) -> TASKDIALOGCONFIG {
        let mut config = TASKDIALOGCONFIG {
            cbSize: size_of::<TASKDIALOGCONFIG>() as u32,
            hInstance: unsafe { GetModuleHandleW(null()) },
            dwFlags: TDF_ALLOW_DIALOG_CANCELLATION | TDF_CAN_BE_MINIMIZED | TDF_CALLBACK_TIMER,
            pszWindowTitle: self.title.as_ptr(),
            pszMainInstruction: self.heading.as_ptr(),
            pszContent: self.text.as_ptr(),
            cButtons: self.buttons.len() as u32,
            pButtons: self.buttons.as_ptr(),
            nDefaultButton: self.buttons[0].nButtonID,
            pfCallback: Some(callback),
            lpCallbackData: window as *const Window as isize,
            ..Default::default()
        };
        if self.footer.len() > 1 {
            config.pszFooter = self.footer.as_ptr();
        }
        match self.kind {
            Kind::Progress => {
                config.dwFlags |= TDF_SHOW_MARQUEE_PROGRESS_BAR;
                config.Anonymous1.pszMainIcon = ICON;
            }
            Kind::Error => config.Anonymous1.pszMainIcon = TD_WARNING_ICON,
        }
        config
    }
}

fn send(hwnd: HWND, message: i32, wparam: WPARAM, lparam: LPARAM) {
    unsafe { SendMessageW(hwnd, message as u32, wparam, lparam) };
}

unsafe extern "system" fn callback(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    _lparam: LPARAM,
    data: isize,
) -> i32 {
    let window = unsafe { &*(data as *const Window) };
    match message as i32 {
        TDN_CREATED => {
            // the window's own icon; without it the title bar and Alt+Tab show an empty one
            let icon = unsafe { LoadIconW(GetModuleHandleW(null()), ICON) } as LPARAM;
            for size in [ICON_SMALL, ICON_BIG] {
                send(hwnd, WM_SETICON as i32, size as usize, icon);
            }
            send(hwnd, TDM_SET_PROGRESS_BAR_MARQUEE, 1, 0);
        }
        TDN_NAVIGATED => send(hwnd, TDM_SET_PROGRESS_BAR_MARQUEE, 1, 0),
        TDN_TIMER => window.refresh(hwnd),
        TDN_BUTTON_CLICKED => return window.clicked(hwnd, wparam as i32),
        _ => {}
    }
    S_OK
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_whole_size_shows_only_when_all_of_it_is_there() {
        let total = 81 * MB + 200_000;
        let shown = |received| {
            let version = Some("0.83.0".to_owned());
            let progress = Progress {
                version,
                received,
                total,
            };
            amount(crate::texts::of("en").unwrap(), &progress)
        };
        assert_eq!(shown(total - 1), "Version 0.83.0\n81 of 82 MB");
        assert_eq!(shown(total), "Version 0.83.0\n82 of 82 MB");
    }
}
