const fs = require('fs');

const PHASES = ['create', 'stat', 'read', 'list', 'rename', 'delete'];

function check(data, known) {
  const problems = [];
  if (data.schema !== 1) problems.push('`schema` must be 1.');
  if (data.command !== 'run') problems.push('Results must come from `winfsperf run`.');
  const tool = data.tool || {};
  if (tool.optimized !== true) problems.push('`tool.optimized` must be true.');
  if (tool.build === 'source') {
    if (!known.includes(tool.source_sha256)) problems.push('`winfsperf.cs` was modified or is not a released version (unknown `source_sha256`).');
  } else if (tool.build !== 'release exe') {
    problems.push('`tool.build` must be `source` or `release exe`.');
  }
  const text = JSON.stringify(data);
  if (/[A-Za-z]:\\\\/.test(text) || /\\\\Users\\\\/i.test(text)) problems.push('The JSON contains something that looks like a path. Remove it before posting.');
  if (/[\w.+-]+@[\w-]+\.[\w.-]+/.test(text)) problems.push('The JSON contains something that looks like an email address. Remove it before posting.');
  const locations = Array.isArray(data.locations) ? data.locations : [];
  if (locations.length === 0) problems.push('There are no locations.');
  let measured = 0;
  for (const l of locations) {
    for (const m of l.small_files || []) {
      measured++;
      for (const p of PHASES) {
        const v = (m.us_per_file || {})[p];
        if (typeof v !== 'number' || !(v > 0.05 && v < 1e6)) problems.push(`Location ${l.id}: \`${p}\` time is missing or out of range.`);
      }
    }
    const c = l.checkout;
    if (c) {
      measured++;
      if (!(c.total_seconds > 0.1 && c.total_seconds < 1e5)) problems.push(`Location ${l.id}: checkout time is out of range.`);
    }
  }
  if (locations.length > 0 && measured === 0) problems.push('No location has measurements.');
  return problems;
}

module.exports = async ({ github, context, core }) => {
  const issue = context.payload.issue;
  const owner = context.repo.owner;
  const repo = context.repo.repo;
  const body = issue.body || '';
  const match = body.match(/```json\s*([\s\S]*?)```/);
  const known = fs.readFileSync('results/known-sources.txt', 'utf8')
    .split(/\r?\n/)
    .map(l => l.trim().split(/\s+/)[0])
    .filter(Boolean);

  let problems = [];
  let data = null;
  if (!match) {
    problems.push('No ```json block was found in the issue.');
  } else {
    try {
      data = JSON.parse(match[1]);
    } catch (e) {
      problems.push(`The JSON does not parse: ${e.message}`);
    }
  }
  if (data) problems = problems.concat(check(data, known));

  const labels = (issue.labels || []).map(l => (typeof l === 'string' ? l : l.name));
  for (const name of ['valid', 'needs-fix']) {
    if (labels.includes(name)) {
      try {
        await github.rest.issues.removeLabel({ owner, repo, issue_number: issue.number, name });
      } catch (e) {
        core.info(`could not remove ${name}: ${e.message}`);
      }
    }
  }

  if (problems.length > 0) {
    await github.rest.issues.addLabels({ owner, repo, issue_number: issue.number, labels: ['result', 'needs-fix'] });
    await github.rest.issues.createComment({
      owner,
      repo,
      issue_number: issue.number,
      body: ['These results could not be accepted yet:', '', ...problems.map(p => `- ${p}`), '', 'Edit the issue to fix them and it will be checked again.'].join('\n'),
    });
    core.notice(`issue ${issue.number}: ${problems.length} problem(s)`);
    return;
  }

  const path = `results/issue-${issue.number}.json`;
  let sha;
  try {
    const existing = await github.rest.repos.getContent({ owner, repo, path });
    sha = existing.data.sha;
  } catch (e) {
    sha = undefined;
  }
  await github.rest.repos.createOrUpdateFileContents({
    owner,
    repo,
    path,
    message: `results from #${issue.number}`,
    content: Buffer.from(JSON.stringify(data, null, 2) + '\n').toString('base64'),
    sha,
  });
  await github.rest.issues.addLabels({ owner, repo, issue_number: issue.number, labels: ['result', 'valid'] });
  await github.rest.issues.createComment({
    owner,
    repo,
    issue_number: issue.number,
    body: `Thanks! The results were validated and saved as [\`${path}\`](../blob/main/${path}).`,
  });
};
