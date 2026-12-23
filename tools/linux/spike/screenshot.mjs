// The launcher's first page in browser mode, in the runner's own headless Chrome over its DevTools protocol (issue #2216): a plain --screenshot is taken
// before Blazor Server has drawn over its websocket. Usage: node --experimental-websocket screenshot.mjs <address file> <png> <html> <cookie file>
// The address holds the token: it is read from the file and never printed. Also writes <png>.txt: the websocket's frames, the console and the failed requests.
import { spawn } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const [addressFile, png, html, cookieFile] = process.argv.slice(2);
const address = readFileSync(addressFile, 'utf8').trim();
const token = new URL(address).searchParams.get('k');
const clean = text => token ? text.replaceAll(token, '***') : text;
const sleep = ms => new Promise(done => setTimeout(done, ms));

const profile = mkdtempSync(join(tmpdir(), 'chrome-'));
const chrome = spawn(process.env.CHROME_BIN || 'google-chrome',
  ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--window-size=1280,900', '--no-first-run', 'about:blank'], { stdio: 'ignore' });
chrome.on('error', e => { console.error(e.message); process.exit(1); });

try {
  // Chrome writes the port it picked into its profile once it listens
  let port;
  for (let i = 0; !port && i < 300; i++, await sleep(100))
    try { port = readFileSync(join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0]; } catch { }
  const page = (await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()).find(t => t.type === 'page');
  const socket = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((open, fail) => { socket.onopen = open; socket.onerror = fail; });

  const waiting = new Map(), seen = [];
  let id = 0, frames = 0;
  socket.onmessage = ({ data }) => {
    const { id: answer, method, params, result, error } = JSON.parse(data);
    if (answer) {
      const [done, fail] = waiting.get(answer);
      if (error) fail(new Error(error.message)); else done(result);
    } else if (method === 'Network.webSocketFrameReceived') frames++;
    else if (method === 'Network.responseReceived' && params.response.status >= 400) seen.push(`${params.response.status} ${params.response.url}`);
    else if (method === 'Runtime.consoleAPICalled') seen.push(`console.${params.type}: ${params.args.map(a => a.value ?? a.description ?? '').join(' ')}`);
    else if (method === 'Runtime.exceptionThrown') seen.push(`exception: ${params.exceptionDetails.exception?.description ?? params.exceptionDetails.text}`);
  };
  const send = (method, params = {}) => new Promise((done, fail) => { waiting.set(++id, [done, fail]); socket.send(JSON.stringify({ id, method, params })); });

  for (const domain of ['Page', 'Network', 'Runtime']) await send(`${domain}.enable`);
  await send('Page.navigate', { url: address });
  // up to a minute for the websocket's first answer, then time for the page to draw and fetch its pictures
  for (let i = 0; !frames && i < 600; i++) await sleep(100);
  await sleep(15000);

  writeFileSync(png, Buffer.from((await send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
  writeFileSync(html, clean((await send('Runtime.evaluate', { expression: 'document.documentElement.outerHTML', returnByValue: true })).result.value));
  const { cookies } = await send('Network.getCookies', { urls: [new URL(address).origin] });
  writeFileSync(cookieFile, cookies.map(c => `${c.name}=${c.value}`).join('; '));
  const report = clean([`websocket frames received: ${frames}`, ...seen].join('\n'));
  writeFileSync(`${png}.txt`, `${report}\n`);
  console.log(report);
} finally {
  chrome.kill();
}
process.exit(0); // the open DevTools socket would keep node running
