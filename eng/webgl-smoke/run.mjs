import { appendFileSync, createReadStream, statSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { extname, resolve, sep } from 'node:path';
import { chromium } from 'playwright';

const [player, log, executablePath] = process.argv.slice(2);
if (!player || !log) throw new Error('Usage: node run.mjs <player directory> <log path> [browser executable]');
const root = resolve(player);
if (!statSync(resolve(root, 'index.html')).isFile()) throw new Error('Missing WebGL index.html');
writeFileSync(log, '');

const mime = {
  '.html': 'text/html',
  '.css': 'text/css',
  '.js': 'text/javascript',
  '.json': 'application/json',
  '.wasm': 'application/wasm'
};
const server = createServer((request, response) => {
  try {
    const pathname = decodeURIComponent(new URL(request.url, 'http://localhost').pathname);
    const file = resolve(root, '.' + (pathname === '/' ? '/index.html' : pathname));
    if (!file.startsWith(root + sep) || !statSync(file).isFile()) throw new Error('Missing resource');
    response.setHeader('Content-Type', mime[extname(file)] ?? 'application/octet-stream');
    createReadStream(file).on('error', () => response.destroy()).pipe(response);
  } catch {
    response.writeHead(404).end();
  }
});

let browser;
try {
  await new Promise((ok, fail) => server.listen(0, '127.0.0.1', ok).once('error', fail));
  browser = await chromium.launch({
    executablePath,
    args: ['--use-angle=swiftshader', '--enable-unsafe-swiftshader']
  });
  const page = await browser.newPage();
  const { promise: finished, resolve: pass, reject: fail } = Promise.withResolvers();
  // Register the wait immediately so a very early engine error is handled.
  finished.catch(() => {});
  const timer = setTimeout(() => fail(new Error('WebGL smoke timed out')), 120_000);
  try {
    page.on('console', message => {
      const text = message.text();
      appendFileSync(log, `${message.type()} ${text}\n`);
      if (text.includes('LUMIN_UNITY_TEST_PASS')) pass();
      if (text.includes('LUMIN_UNITY_TEST_FAIL')) fail(new Error('Unity smoke failed'));
    });
    page.on('pageerror', error => {
      appendFileSync(log, `${error.stack ?? error}\n`);
      fail(error);
    });
    await page.goto(`http://127.0.0.1:${server.address().port}/`);
    await finished;
  } finally {
    clearTimeout(timer);
  }
} finally {
  try { await browser?.close(); }
  finally { server.close(); }
}
