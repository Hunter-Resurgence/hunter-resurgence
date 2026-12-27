//! A stand-in for the public releases on 127.0.0.1: a fixed address that redirects to the newest release's file, which redirects to where the bytes are.

use std::collections::VecDeque;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{Ipv4Addr, TcpListener, TcpStream};
use std::sync::{Arc, Mutex};
use std::time::Duration;

/// What goes wrong with the next requests for the bytes, one each.
#[allow(dead_code)] // each user of this module needs some of them
pub enum Fault {
    /// The connection ends after this many bytes.
    Cut(usize),
    Status(u16),
    /// Announces more bytes than any disk has room for.
    Huge,
    /// This release takes the place of the newest one before the request is answered.
    Newer(Release),
    /// An answer to `Range` that starts at the wrong byte.
    WrongPart,
    /// An answer to `Range` with this many bytes more than the rest.
    Longer(usize),
}

#[derive(Clone)]
pub struct Release {
    pub version: &'static str,
    pub file: Vec<u8>,
}

struct State {
    newest: Release,
    faults: VecDeque<Fault>,
    /// The `Range` header of each request for the bytes.
    ranges: Vec<Option<String>>,
}

#[derive(Clone)]
pub struct Server {
    /// The fixed address.
    pub setup: &'static str,
    state: Arc<Mutex<State>>,
    /// Between two pieces of the file.
    pause: Duration,
}

impl Server {
    pub fn start(
        newest: Release,
        faults: impl IntoIterator<Item = Fault>,
        pause: Duration,
    ) -> Server {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        let setup = format!("http://127.0.0.1:{port}/o/r/releases/latest/download/Setup.exe");
        let server = Server {
            setup: setup.leak(),
            state: Arc::new(Mutex::new(State {
                newest,
                faults: faults.into_iter().collect(),
                ranges: Vec::new(),
            })),
            pause,
        };
        let answering = server.clone();
        std::thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                let server = answering.clone();
                // a client that goes away early is part of the tests
                std::thread::spawn(move || drop(server.answer(stream)));
            }
        });
        server
    }

    #[allow(dead_code)]
    pub fn ranges(&self) -> Vec<Option<String>> {
        self.state.lock().unwrap().ranges.clone()
    }

    fn answer(&self, mut stream: TcpStream) -> std::io::Result<()> {
        let mut lines = BufReader::new(stream.try_clone()?).lines();
        let request = lines.next().unwrap()?;
        let path = request.split(' ').nth(1).unwrap().to_owned();
        let headers: Vec<String> = lines
            .map_while(Result::ok)
            .take_while(|l| !l.is_empty())
            .collect();
        let header = |name: &str| {
            headers.iter().find_map(|h| {
                let (key, value) = h.split_once(": ")?;
                key.eq_ignore_ascii_case(name).then(|| value.to_owned())
            })
        };
        let redirect = |to: String| {
            format!(
                "HTTP/1.1 302 Found\r\nLocation: {to}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"
            )
        };

        let mut state = self.state.lock().unwrap();
        if path.contains("/latest/") {
            let to = format!("/o/r/releases/download/v{}/Setup.exe", state.newest.version);
            return stream.write_all(redirect(to).as_bytes());
        }
        if path.contains("/releases/download/") {
            return stream.write_all(redirect("/files/1?sig=a%2Bb".into()).as_bytes());
        }
        assert_eq!(
            path, "/files/1?sig=a%2Bb",
            "a signed address arrives as it was given"
        );

        let range = header("Range");
        state.ranges.push(range.clone());
        let mut cut = usize::MAX;
        let mut shift = 0;
        let mut extra = 0;
        match state.faults.pop_front() {
            Some(Fault::Cut(after)) => cut = after,
            Some(Fault::Status(status)) => {
                let answer = format!(
                    "HTTP/1.1 {status} No\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"
                );
                return stream.write_all(answer.as_bytes());
            }
            Some(Fault::Huge) => {
                let answer = format!(
                    "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {}\r\n\r\n",
                    8u64 << 40
                );
                stream.write_all(answer.as_bytes())?;
                // until the client hangs up
                return stream.read(&mut [0]).map(drop);
            }
            Some(Fault::Newer(release)) => state.newest = release,
            Some(Fault::WrongPart) => shift = 1,
            Some(Fault::Longer(by)) => extra = by,
            None => {}
        }
        let Release { version, file } = state.newest.clone();
        drop(state);

        let etag = format!("\"{version}\"");
        let from = range
            .filter(|_| header("If-Range").as_ref() == Some(&etag))
            .and_then(|r| {
                r.strip_prefix("bytes=")?
                    .strip_suffix('-')?
                    .parse::<usize>()
                    .ok()
            });
        let (status, body, part) = match from {
            Some(from) => {
                let from = from - shift;
                let part = format!(
                    "Content-Range: bytes {from}-{}/{}\r\n",
                    file.len() - 1,
                    file.len()
                );
                let body = [&file[from..], &vec![0; extra]].concat();
                ("206 Partial Content", body, part)
            }
            None => ("200 OK", file, String::new()),
        };
        write!(
            stream,
            "HTTP/1.1 {status}\r\nConnection: close\r\nETag: {etag}\r\nContent-Length: {}\r\n{part}\r\n",
            body.len()
        )?;
        for piece in body[..body.len().min(cut)].chunks(64 * 1024) {
            stream.write_all(piece)?;
            std::thread::sleep(self.pause);
        }
        Ok(())
    }
}
