// The whole scheduled report in one command, run on the home PC:
//   node tools/daily-report.mjs            judge new vacancies, save verdicts, print the report (marks it delivered)
//   node tools/daily-report.mjs --dry-run  judge only: nothing is saved on the server, counts are printed
// This script holds the SSH access; the model that reads vacancy texts has no tools (see judge.mjs).
// Where the scanner runs: JOBS_SSH_HOST (an ~/.ssh/config alias) and JOBS_SERVER_DIR, from the environment or from
// tools/local.json ({"sshHost": "...", "serverDir": "..."}, git-ignored); JOBS_SSH = the ssh binary.
import { spawn } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { claudeArgs, judge, runClaude } from './judge.mjs';
import { fileURLToPath, pathToFileURL } from 'node:url';

const SSH = process.env.JOBS_SSH ?? 'C:/Windows/System32/OpenSSH/ssh.exe';
const localFile = fileURLToPath(new URL('./local.json', import.meta.url));
const local = existsSync(localFile) ? JSON.parse(readFileSync(localFile, 'utf8')) : {};
const HOST = process.env.JOBS_SSH_HOST ?? local.sshHost;
const DIR = process.env.JOBS_SERVER_DIR ?? local.serverDir ?? '/opt/apps/jobs-scanner';
const LIMIT = 150;

// The host goes to ssh as an argument and the folder into the remote shell: plain names and paths only
// (a host starting with "-" would be read as an ssh option)
export function checkTarget(host, dir) {
  if (!host) return 'не задано сервер: JOBS_SSH_HOST або tools/local.json {"sshHost": "..."}';
  if (!/^[A-Za-z0-9_][\w.@-]*$/.test(host)) return `недопустиме ім'я сервера: ${host}`;
  if (!/^\/[\w./-]*$/.test(dir) || dir.includes('..')) return `недопустима тека на сервері: ${dir}`;
  return null;
}
const MODEL = process.env.JUDGE_MODEL ?? 'opus';

// Only fixed commands from this file are ever sent, never text from the server or the model
function ssh(command, input = '') {
  return new Promise((resolve, reject) => {
    const child = spawn(SSH, ['-o', 'BatchMode=yes', '-o', 'ConnectTimeout=20', HOST, `cd ${DIR} && ${command}`],
      { windowsHide: true });
    let out = '', err = '';
    child.stdout.setEncoding('utf8').on('data', d => { out += d; });
    child.stderr.setEncoding('utf8').on('data', d => { err += d; });
    child.stdin.on('error', () => { /* reported on close */ });
    child.on('error', reject);
    child.on('close', code => {
      if (code === 0) return resolve(out);
      const timeout = /timed out/i.test(err);
      reject(new Error(timeout
        ? 'SSH до сервера не відповідає: найімовірніше, змінився домашній IP і firewall сервера його не пускає'
        : `команда на сервері завершилась з кодом ${code}: ${(err || out).trim().slice(0, 400)}`));
    });
    child.stdin.end(input);
  });
}

// "now YYYY-MM-DD HH:MM:SS" + the last history.log line -> warning or null; both are server-local time
export function scanWarning(output) {
  const now = output.match(/^now (\d{4}-\d\d-\d\d) (\d\d:\d\d:\d\d)/m);
  const last = output.trim().split('\n').at(-1) ?? '';
  const ran = last.match(/^(\d{4}-\d\d-\d\d) (\d\d:\d\d:\d\d) (.*)$/);
  if (!now || !ran) return 'Не вдалося прочитати журнал сканів на сервері';
  const ageMinutes = (Date.parse(`${now[1]}T${now[2]}Z`) - Date.parse(`${ran[1]}T${ran[2]}Z`)) / 60_000;
  if (ageMinutes > 60) return `Останній скан на сервері був о ${ran[2].slice(0, 5)} ${ran[1]}, новий не відбувся`;
  if (ran[3].startsWith('skipped')) return 'Скан на сервері пропущено: попередній ще тривав';
  return /\bexit=0\b/.test(ran[3]) ? null : 'Скан на сервері завершився з помилкою';
}

export const isEvening = output => (output.match(/^now \S+ (\d\d:\d\d)/m)?.[1] ?? '') >= '20:30';

async function main(dryRun) {
  const targetError = checkTarget(HOST, DIR);
  if (targetError) throw new Error(targetError);
  const warnings = [];
  const log = await ssh(`date '+now %F %T' && tail -1 logs/history.log`);
  const scan = scanWarning(log);
  if (scan) warnings.push(scan);

  // A failed judging never blocks the report: unjudged vacancies are listed there as such
  try {
    const pending = JSON.parse(await ssh(`./jobs.sh pending --limit ${LIMIT}`));
    if (pending.items.length > 0) {
      const { model, verdicts, errors } = await judge(pending, p => runClaude(p, { args: claudeArgs(MODEL) }));
      for (const e of errors) warnings.push(`ШІ не оцінив частину вакансій (${e})`);
      if (dryRun) {
        const count = {};
        for (const v of verdicts) count[`${v.profile} ${v.verdict}`] = (count[`${v.profile} ${v.verdict}`] ?? 0) + 1;
        console.log(`Пробний запуск: чекали ${pending.items.length}, оцінено ${verdicts.length}, модель ${model}`, count);
      } else if (verdicts.length > 0) {
        await ssh('./jobs.sh verdicts-import', JSON.stringify({ model, verdicts }));
      }
      const left = pending.total - verdicts.length;
      if (left > 0) warnings.push(`Ще ${left} вакансій чекають оцінки ШІ: дооціню в наступних запусках`);
    } else if (dryRun) console.log('Пробний запуск: нових вакансій для оцінки немає');
  } catch (e) {
    warnings.push(`Оцінка ШІ не вдалася: ${e.message}`);
  }

  for (const w of warnings) console.log(`⚠ ${w}`);
  if (dryRun) return;
  if (warnings.length > 0) console.log();
  process.stdout.write(await ssh(`./jobs.sh report --mark${isEvening(log) ? ' --digest' : ''}`));
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  main(process.argv.includes('--dry-run')).catch(e => {
    console.log(`⚠ ${e.message}`);
    process.exitCode = 1;
  });
}
