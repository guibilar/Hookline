// Starts the real system for the tests: a new database, the API with the dashboard, one worker, and the sample receiver.
// Before this: "dotnet build -c Release" and "npm run build".
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import pg from 'pg';
import { ADMIN_KEY, API_URL, RECEIVER_URL } from './settings.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));

// The same setting and default as the load test: a server where the user can create databases.
const server = process.env.HOOKLINE_TEST_DB ?? 'Host=127.0.0.1;Port=5440;Username=hookline;Password=hookline;Database=postgres';
const parts = Object.fromEntries(
  server.split(';').filter(Boolean).map((p) => [p.slice(0, p.indexOf('=')).trim().toLowerCase(), p.slice(p.indexOf('=') + 1).trim()]),
);
const database = `hookline_e2e_${randomUUID().replaceAll('-', '')}`;

async function sql(text) {
  const client = new pg.Client({
    host: parts.host, port: Number(parts.port ?? 5432), user: parts.username, password: parts.password, database: parts.database,
  });
  await client.connect();
  try {
    await client.query(text);
  } finally {
    await client.end();
  }
}

const environment = {
  ...process.env,
  Hookline__ConnectionString: `${server.replace(/;?\s*Database=[^;]*/i, '')};Database=${database};Maximum Pool Size=20`,
  Hookline__MasterKey: Buffer.alloc(32).toString('base64'),
  Hookline__AdminKey: ADMIN_KEY,
  Hookline__RequireHttps: 'false',
  Hookline__AllowedPrivateHosts__0: '127.0.0.1',
  // Two attempts and a circuit that opens after three failures and stays open: a broken endpoint gets to a state
  // that does not change during a test.
  Hookline__MaxAttempts: '2',
  Hookline__BackoffBase: '00:00:00.200',
  Hookline__CircuitThreshold: '3',
  Hookline__CircuitCooldown: '00:10:00',
  Logging__LogLevel__Default: 'Warning',
};

const children = [];
let stopping = false;

async function stop(code) {
  if (stopping) return;
  stopping = true;
  for (const child of children) child.kill('SIGKILL');
  await sql(`drop database if exists ${database} with (force)`).catch((e) => console.error(e.message));
  process.exit(code);
}

function start(folder, dll, url) {
  // The API serves the dashboard from the folder wwwroot of its project folder.
  const cwd = `${root}${folder}`;
  const path = `bin/Release/net10.0/${dll}.dll`;
  if (!existsSync(`${cwd}/${path}`)) throw new Error(`${dll} is not built. Run: dotnet build -c Release`);
  const child = spawn('dotnet', [path], { cwd, stdio: ['ignore', 'inherit', 'inherit'], env: { ...environment, ...(url && { ASPNETCORE_URLS: url }) } });
  child.on('exit', (code) => {
    if (!stopping) console.error(`${dll} stopped with code ${code}.`);
    void stop(1);
  });
  children.push(child);
}

process.on('SIGTERM', () => void stop(0));
process.on('SIGINT', () => void stop(0));

try {
  if (!existsSync(`${root}src/Hookline.Api/wwwroot/index.html`)) throw new Error('The dashboard is not built. Run: npm run build');
  await sql(`create database ${database}`);
  start('src/Hookline.Api', 'Hookline.Api', API_URL);
  start('src/Hookline.Worker', 'Hookline.Worker');
  start('samples/Hookline.Receiver', 'Hookline.Receiver', RECEIVER_URL);
} catch (e) {
  console.error(e.message);
  await stop(1);
}
