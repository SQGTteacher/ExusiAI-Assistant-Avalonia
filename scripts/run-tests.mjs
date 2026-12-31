#!/usr/bin/env node
// r81 仓库统一测试入口：标准干净环境直接 node scripts/run-tests.mjs <project...> [dotnet test 参数...]。
// 每次调用由父进程新建随机一次性运行根，为真实NTFS专项逐用例预建自有真实链接工作区；
// 子 dotnet test 共享该根但只能认领各自槽位。无论失败/取消，父进程先摘除重解析点再清理自有树。
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawn, spawnSync } from 'node:child_process';

const raw = process.argv.slice(2);
const projects = [];
const forward = [];
for (let i = 0; i < raw.length; i++) {
  if (raw[i].endsWith('.csproj')) projects.push(raw[i]);
  else forward.push(raw[i]);
}
if (projects.length === 0) {
  console.error('用法: node scripts/run-tests.mjs <测试.csproj>... [dotnet test 选项...]');
  process.exit(2);
}

let activeChild = null;
let cancelledBySignal = null;
function terminateOwnChild(signal) {
  cancelledBySignal = signal || 'SIGINT';
  if (!activeChild || !activeChild.pid) return;
  if (process.platform === 'win32') {
    spawnSync('taskkill', ['/PID', String(activeChild.pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
  } else {
    try { activeChild.kill('SIGTERM'); } catch {}
  }
}
for (const sig of ['SIGINT', 'SIGTERM']) process.on(sig, () => terminateOwnChild(sig));

function pad(n) { return String(n).padStart(2, '0'); }
function localDateObject(base) {
  const d = new Date(base.valueOf());
  d.setHours(12, 0, 0, 0);
  d.setDate(d.getDate() - 400);
  return d;
}
function dateText(d) { return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()); }
function isValidDateText(text) {
  if (typeof text !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(text)) return false;
  const [year, month, day] = text.split('-').map(Number);
  if (year < 1900 || year > 9999) return false;
  const date = new Date(Date.UTC(year, month - 1, day));
  return date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day;
}
const runOwnerMarkerName = '.exusi-run-owner.json';
function writeRunOwnerMarker(runRoot, nonce) {
  const marker = path.join(runRoot, runOwnerMarkerName);
  fs.writeFileSync(marker, JSON.stringify({ formatVersion: 1, owner: 'r81-parent-runner', root: runRoot, nonce }), { encoding: 'utf8', flag: 'wx' });
}
function verifyOwnedRunRoot(runRoot, nonce) {
  const st = fs.lstatSync(runRoot);
  if (st.isSymbolicLink() || !st.isDirectory()) throw new Error('run root is no longer a real ordinary directory: ' + runRoot);
  const marker = path.join(runRoot, runOwnerMarkerName);
  const markerStat = fs.lstatSync(marker);
  if (markerStat.isSymbolicLink() || !markerStat.isFile()) throw new Error('run root ownership marker is not an ordinary file: ' + marker);
  if (markerStat.size > 65536) throw new Error('run root ownership marker is unexpectedly large');
  const record = JSON.parse(fs.readFileSync(marker, 'utf8'));
  if (record.formatVersion !== 1 || record.owner !== 'r81-parent-runner' || record.nonce !== nonce
      || typeof record.root !== 'string' || path.resolve(record.root).toLowerCase() !== path.resolve(runRoot).toLowerCase())
    throw new Error('run root ownership marker does not match this parent invocation: ' + runRoot);
}
function cleanDiagnosticText(value, runRoot) {
  const text = String(value ?? '').replaceAll(runRoot, '<run-root>').replace(/[\r\n]/g, ' ');
  return text.length <= 1200 ? text : text.slice(0, 1200) + '...';
}
function collectOwnershipRefusals(evidenceDir, runId, runRoot) {
  let names;
  try { names = fs.readdirSync(evidenceDir); }
  catch (e) { if (e.code === 'ENOENT') return []; throw e; }
  const out = [];
  for (const name of names.filter(n => n.startsWith('ownership-refusal-') && n.endsWith('.json')).sort()) {
    const full = path.join(evidenceDir, name);
    try {
      const st = fs.lstatSync(full);
      if (st.isSymbolicLink() || !st.isFile() || st.size > 32768) {
        out.push({ file: name, invalid: 'not a regular bounded diagnostic file' });
        continue;
      }
      const raw = JSON.parse(fs.readFileSync(full, 'utf8'));
      if (raw.runId !== runId) continue;
      out.push({
        file: name,
        processId: Number.isInteger(raw.processId) ? raw.processId : null,
        slotId: cleanDiagnosticText(raw.slotId, runRoot),
        owner: cleanDiagnosticText(raw.owner, runRoot),
        reasonCode: cleanDiagnosticText(raw.reasonCode, runRoot),
        reason: cleanDiagnosticText(raw.reason, runRoot),
        recordedAtUtc: cleanDiagnosticText(raw.recordedAtUtc, runRoot),
      });
    } catch (e) { out.push({ file: name, invalid: cleanDiagnosticText('unreadable refusal diagnostic: ' + e.message, runRoot) }); }
  }
  return out;
}

function rolesForProject(project) {
  const actual = path.resolve(project).toLowerCase();
  const homework = path.resolve('tests', 'ExusiAI.Plugin.HomeworkBoard.Tests', 'ExusiAI.Plugin.HomeworkBoard.Tests.csproj').toLowerCase();
  const classIsland = path.resolve('tests', 'ExusiAI.ClassIsland.Tests', 'ExusiAI.ClassIsland.Tests.csproj').toLowerCase();
  if (actual === homework) return Array(3).fill('homework-linked-old');
  if (actual === classIsland) return Array(4).fill('atomic-linked');
  return [];
}

function existsLstat(p) { try { fs.lstatSync(p); return true; } catch (e) { if (e.code === 'ENOENT') return false; throw e; } }
function removeOwnedTree(p) {
  let st;
  try { st = fs.lstatSync(p); } catch (e) { if (e.code === 'ENOENT') return; throw e; }
  if (st.isSymbolicLink()) {
    try { fs.unlinkSync(p); }
    catch (e) {
      if (process.platform !== 'win32') throw e;
      fs.rmdirSync(p); // Windows junction: 只移除重解析点自身，不递归目标。
    }
    if (existsLstat(p)) throw new Error('reparse point was not detached: ' + p);
    return;
  }
  if (st.isDirectory()) {
    for (const name of fs.readdirSync(p)) removeOwnedTree(path.join(p, name));
    fs.rmdirSync(p);
    return;
  }
  try { fs.chmodSync(p, 0o666); } catch {}
  fs.unlinkSync(p);
}

function homeworkDayJson(oldDate) {
  return JSON.stringify({
    SchemaVersion: 1,
    Date: oldDate,
    ClassName: '本轮自建模拟外部班',
    Template: 'six-rows-two-columns',
    UpdatedAt: '2026-01-01T00:00:00+00:00',
    Entries: [{ SubjectId: 'chinese', Visible: true, Runs: [{ Text: '本轮父进程自建哨兵，不含任何真实作业', Bold: true, Color: '#E96048', Highlight: '#5A3A10', Scale: 1.6 }] }],
  });
}

function prepareSlot(runRoot, role, oldDate) {
  const root = path.join(runRoot, 'fixtures', role + '-' + crypto.randomUUID());
  fs.mkdirSync(root, { recursive: true });
  const nonce = crypto.randomUUID();
  fs.writeFileSync(path.join(root, '.exusi-owned.json'), JSON.stringify({ formatVersion: 1, owner: 'r81-parent-runner', role, nonce, root, oldDate }), { encoding: 'utf8', flag: 'wx' });
  if (role === 'homework-linked-old') {
    const ext = path.join(root, 'simulated-external');
    const days = path.join(root, 'days');
    fs.mkdirSync(ext, { recursive: true }); fs.mkdirSync(days, { recursive: true });
    const json = Buffer.from(homeworkDayJson(oldDate), 'utf8');
    const victim = path.join(ext, oldDate + '.json');
    fs.writeFileSync(victim, json, { flag: 'wx' });
    fs.writeFileSync(victim + '.bak', json, { flag: 'wx' });
    const link = path.join(days, oldDate + '.json');
    fs.symlinkSync(victim, link, 'file');
    fs.writeFileSync(link + '.bak', json, { flag: 'wx' });
    const st = fs.lstatSync(link);
    if (!st.isSymbolicLink()) throw new Error('created homework main is not a real NTFS symlink');
  } else if (role === 'atomic-linked') {
    const dir = path.join(root, 'atomic');
    fs.mkdirSync(dir, { recursive: true });
    const victim = path.join(dir, 'victim.txt');
    fs.writeFileSync(victim, Buffer.from('r81 本轮父进程自建原子目标，绝不含真实用户数据。', 'utf8'), { flag: 'wx' });
    const link = path.join(dir, 'candidate.txt');
    fs.symlinkSync(victim, link, 'file');
    if (!fs.lstatSync(link).isSymbolicLink()) throw new Error('created atomic candidate is not a real NTFS symlink');
  } else throw new Error('unknown owned fixture role: ' + role);
  return { role, root, nonce, oldDate };
}

async function runOne(project) {
  const startedAt = new Date().toISOString();
  const parentBase = process.env.EXUSIAI_R81_PARENT_TEMP ? path.resolve(process.env.EXUSIAI_R81_PARENT_TEMP) : os.tmpdir();
  fs.mkdirSync(parentBase, { recursive: true });
  const runRoot = fs.mkdtempSync(path.join(parentBase, 'exusi-r81-run-'));
  const runNonce = crypto.randomUUID();
  // 证据目录由父进程选定且在运行根之外：优先复用既有摘要目录；未配置时用运行根的兄弟路径，仅真正有拒绝记录时才由写入方创建。
  const evidenceDirectory = process.env.EXUSIAI_R81_TEST_SUMMARY_DIR
    ? path.resolve(process.env.EXUSIAI_R81_TEST_SUMMARY_DIR) : runRoot + '-evidence';
  const slots = [];
  let oldDate = null, roles = [];
  let exitCode = 1, preparationError = null, cleanupError = null, stdoutBytes = 0, stderrBytes = 0, tail = '';
  let childProcessExitCode = null, ownershipRefusals = [], diagnosticCollectionError = null;
  try {
    writeRunOwnerMarker(runRoot, runNonce);
    // 正常运行始终自动取当天前400天；仅验收可用经过严格日历校验的 override 验证跨午夜/日期变化。
    const overrideDate = process.env.EXUSIAI_R81_RUN_DATE_OVERRIDE || '';
    if (overrideDate && !isValidDateText(overrideDate)) throw new Error('EXUSIAI_R81_RUN_DATE_OVERRIDE must be a valid yyyy-MM-dd date');
    oldDate = overrideDate || dateText(localDateObject(new Date()));
    roles = rolesForProject(project);
    fs.mkdirSync(path.join(runRoot, 'fixtures'), { recursive: true });
    for (const role of roles) slots.push(prepareSlot(runRoot, role, oldDate));
    const manifest = path.join(runRoot, 'ntfs-pool.json');
    fs.writeFileSync(manifest, JSON.stringify({ formatVersion: 1, runRoot, runDate: oldDate, slots }, null, 2), 'utf8');
    const env = { ...process.env, TEMP: runRoot, TMP: runRoot, EXUSIAI_R81_NTFS_POOL: manifest, EXUSIAI_R81_RUN_ROOT: runRoot, EXUSIAI_R81_RUN_DATE: oldDate, EXUSIAI_R81_RUN_ID: runNonce, EXUSIAI_R81_OWNERSHIP_DIAGNOSTICS: evidenceDirectory };
    delete env.EXUSIAI_P1_3_FIXTURE_ROOT;
    console.log('[r81-run-tests] prepare platform=' + process.platform + ' project=' + project + ' runRoot=' + runRoot + ' oldDate=' + oldDate + ' slots=' + roles.join(','));
    exitCode = await new Promise((resolve, reject) => {
      // 仅runner清理边界自检：由本轮临时自建Node脚本模拟子进程；正常路径始终执行dotnet，不改变退出码/清理判定。
      const selftestChild = process.env.EXUSIAI_R82_RUNNER_SELFTEST_CHILD;
      const child = selftestChild
        ? spawn(process.execPath, [selftestChild], { env, cwd: process.cwd(), stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true })
        : spawn('dotnet', ['test', project, ...forward, '-p:UseSharedCompilation=false'], { env, cwd: process.cwd(), stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
      activeChild = child;
      // 仅验收用自取消开关：走与真实Ctrl+C相同的 terminateOwnChild/finally 路径，绝不是测试跳过或通过开关。
      const cancelAfter = Number(process.env.EXUSIAI_R81_CANCEL_AFTER_MS || '0');
      const cancelTimer = cancelAfter > 0 ? setTimeout(() => terminateOwnChild('SELF_CANCEL_PROBE'), cancelAfter) : null;
      child.on('close', () => { if (cancelTimer) clearTimeout(cancelTimer); });
      const capture = (chunk, stream) => {
        const text = chunk.toString('utf8');
        if (stream === 'out') stdoutBytes += chunk.length; else stderrBytes += chunk.length;
        tail = (tail + text).slice(-4000);
        (stream === 'out' ? process.stdout : process.stderr).write(chunk);
      };
      child.stdout.on('data', c => capture(c, 'out'));
      child.stderr.on('data', c => capture(c, 'err'));
      child.on('error', reject);
      child.on('close', (code, signal) => { activeChild = null; resolve(code === null ? 1 : code); });
    });
    childProcessExitCode = exitCode;
  } catch (e) {
    preparationError = e && e.stack ? e.stack : String(e);
    console.error('[r81-run-tests] preparation/child error: ' + preparationError);
  } finally {
    if (activeChild) { try { if (process.platform === 'win32') spawnSync('taskkill', ['/PID', String(activeChild.pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true }); else activeChild.kill('SIGTERM'); } catch {} }
    try {
      // 先读运行根外证据；只接受白名单字段。正常退出/普通断言失败不会产生拒绝记录，也不据此分类。
      ownershipRefusals = collectOwnershipRefusals(evidenceDirectory, runNonce, runRoot);
    } catch (e) { diagnosticCollectionError = e && e.stack ? e.stack : String(e); console.error('[r81-run-tests] diagnostic collection failed: ' + diagnosticCollectionError); }
    try {
      // 子对象只拒绝本对象释放；父进程仍拥有运行根。只有父根标记、类型仍匹配时才清理槽位，不跟随可疑根。
      verifyOwnedRunRoot(runRoot, runNonce);
      removeOwnedTree(runRoot);
      if (existsLstat(runRoot)) throw new Error('run root still exists after verified cleanup: ' + runRoot);
    } catch (e) { cleanupError = e && e.stack ? e.stack : String(e); console.error('[r81-run-tests] cleanup failed: ' + cleanupError); }
  }
  let rootPresent = true;
  try { rootPresent = existsLstat(runRoot); } catch { rootPresent = true; }
  if (rootPresent && !cleanupError) cleanupError = 'run root still exists after cleanup; diagnostics preserved: ' + runRoot;
  if (cleanupError || preparationError || rootPresent) exitCode = 1;
  if (diagnosticCollectionError || ownershipRefusals.length > 0) exitCode = 1;
  if (cancelledBySignal) exitCode = 1;
  const summary = {
    project, platform: process.platform, node: process.version, startedAt, finishedAt: new Date().toISOString(),
    runRoot, oldDate, preparedRoles: roles, slotCount: slots.length, childExitCode: exitCode, childProcessExitCode,
    preparationError, cleanupError, cancelledBySignal, stdoutBytes, stderrBytes, capturedTail: tail,
    cleanupVerified: !rootPresent, ownershipRefusals, diagnosticCollectionError,
    diagnosticsDirectory: evidenceDirectory, diagnosticsRetained: ownershipRefusals.length > 0 || diagnosticCollectionError !== null || cleanupError !== null,
  };
  const summaryDir = process.env.EXUSIAI_R81_TEST_SUMMARY_DIR;
  if (summaryDir) {
    fs.mkdirSync(summaryDir, { recursive: true });
    const name = path.basename(project, '.csproj') + '-' + Date.now() + '-' + process.pid + '.json';
    fs.writeFileSync(path.join(summaryDir, name), JSON.stringify(summary, null, 2), 'utf8');
  }
  console.log('[r81-run-tests] summary ' + JSON.stringify({ project, platform: summary.platform, runRoot, oldDate, slots: slots.length, exitCode, childProcessExitCode, preparationError: !!preparationError, cleanupError: !!cleanupError, cleanupVerified: summary.cleanupVerified, ownershipRefusals: ownershipRefusals.length, diagnosticsDirectory: evidenceDirectory, cancelledBySignal, stdoutBytes, stderrBytes }));
  return exitCode;
}

let finalCode = 0;
for (const project of projects) {
  const code = await runOne(project);
  if (code !== 0) finalCode = code;
  if (cancelledBySignal) break;
}
process.exitCode = finalCode;
