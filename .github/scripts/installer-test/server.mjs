// A stand-in for GitHub for run.ps1, on a test PC whose hosts file points github.com at 127.0.0.1: the shipped small installer talks to it unchanged, over https.
// node server.mjs <folder with github.pfx, untrusted.pfx, ca.crl>
//   https 127.0.0.1:443   the fixed address, the release's address and the file's address, as GitHub answers them
//   http  127.0.0.1:8081  POST /plan (what the next requests get), GET /log (what was asked)
//   http  127.0.0.1:8082  /ca.crl, the test authority's list of revoked certificates
//   http  127.0.0.1:8888  a proxy, to this server or (plan.real) to the real address at plan.rate; 8889: one that wants a name and a password
import { createReadStream, readFileSync, statSync } from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import tls from 'node:tls';

const folder = process.argv[2];
// file: what is served; version: in the address; delay: before each answer (ms); rate: bytes per second;
// faults: one per request for the bytes, then none: { status } | { cut: bytes } | { stall: bytes, ms } | { location }; always: the same for every request; untrusted: a certificate nobody trusts
const calm = { file: '', version: '9.9.9', delay: 0, rate: 0, faults: [], always: null, untrusted: false, crl: true, real: false };
let plan = { ...calm };
let log = [];

const contexts = Object.fromEntries(['github', 'untrusted'].map((n) => [n, tls.createSecureContext({ pfx: readFileSync(join(folder, `${n}.pfx`)), passphrase: 'test' })]));
const github = https.createServer({ SNICallback: (_, done) => done(null, contexts[plan.untrusted ? 'untrusted' : 'github']) }, async (request, response) => {
  const now = plan;
  await sleep(now.delay);
  const redirect = (to) => response.writeHead(302, { Location: to, 'Content-Length': 0 }).end();
  if (request.url.includes('/releases/latest/download/')) return redirect(`https://github.com/o/r/releases/download/v${now.version}/HunterResurgence-win-Setup.exe`);
  if (request.url.includes('/releases/download/')) return redirect('https://release-assets.githubusercontent.com/files/1?sig=a%2Bb');
  log.push({ url: request.url, range: request.headers.range ?? null });
  const fault = now.always ?? now.faults.shift() ?? {};
  if (fault.location) return redirect(fault.location);
  if (fault.status) return response.writeHead(fault.status, { 'Content-Length': 0 }).end();
  const { size, mtimeMs } = statSync(now.file);
  const etag = `"${size}-${mtimeMs}"`;
  const from = request.headers['if-range'] === etag ? Number(/^bytes=(\d+)-$/.exec(request.headers.range ?? '')?.[1] ?? 0) : 0;
  const headers = { ETag: etag, 'Content-Length': size - from };
  if (from) headers['Content-Range'] = `bytes ${from}-${size - 1}/${size}`;
  response.writeHead(from ? 206 : 200, headers);
  let sent = 0;
  try {
    for await (let piece of createReadStream(now.file, { start: from, highWaterMark: now.rate ? Math.max(1024, now.rate / 8) : 256 * 1024 })) {
      if (fault.cut !== undefined && sent + piece.length > fault.cut) piece = piece.subarray(0, fault.cut - sent);
      if (!response.write(piece)) await Promise.race([new Promise((r) => response.once('drain', r)), new Promise((r) => response.once('close', r))]);
      sent += piece.length;
      if (response.destroyed) return;
      if (fault.cut !== undefined && sent >= fault.cut) { await sleep(200); return response.destroy(); }
      if (fault.stall !== undefined && sent >= fault.stall) { await sleep(fault.ms); fault.stall = undefined; }
      if (now.rate) await sleep(125);
    }
    response.end();
  } catch { response.destroy(); }
});
github.listen(443, '127.0.0.1');

http.createServer(async (request, response) => {
  if (request.method === 'POST') {
    let text = '';
    for await (const part of request) text += part;
    plan = { ...calm, ...JSON.parse(text) };
    log = [];
  }
  response.setHeader('Content-Type', 'application/json');
  response.end(JSON.stringify(log));
}).listen(8081, '127.0.0.1');

http.createServer((request, response) => {
  log.push({ url: request.url });
  if (!plan.crl) return request.socket.destroy();
  response.end(readFileSync(join(folder, 'ca.crl')));
}).listen(8082, '127.0.0.1');

for (const [port, closed] of [[8888, false], [8889, true]]) {
  const proxy = http.createServer((_, response) => response.writeHead(501).end());
  proxy.on('connect', (request, socket) => {
    socket.on('error', () => {});
    log.push({ proxy: port, connect: request.url });
    if (closed) return socket.end('HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm="test"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n');
    const { real, rate } = plan;
    const target = net.connect(443, real ? request.url.split(':')[0] : '127.0.0.1', () => { socket.write('HTTP/1.1 200 OK\r\n\r\n'); socket.pipe(target); });
    target.on('data', (piece) => {
      socket.write(piece);
      if (rate) { target.pause(); setTimeout(() => target.resume(), piece.length * 1000 / rate); }
    });
    target.on('end', () => socket.end());
    target.on('error', () => socket.destroy());
    socket.on('close', () => target.destroy());
  });
  proxy.listen(port, '127.0.0.1');
}
process.on('uncaughtException', (e) => console.error(e.message));
console.log('ready');
