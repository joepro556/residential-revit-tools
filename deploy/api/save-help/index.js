const https = require('https');

const REPO_OWNER = 'Bimaire';
const REPO_NAME = 'CT-Revit';
const FILE_PATH = 'deploy/help/ribbon-help.html';
const BRANCH = 'master';

module.exports = async function (context, req) {
  const token = process.env.GITHUB_PAT;
  if (!token) {
    context.res = { status: 500, body: { error: 'GITHUB_PAT not configured' } };
    return;
  }

  const html = req.body?.html;
  if (!html) {
    context.res = { status: 400, body: { error: 'Missing html in request body' } };
    return;
  }

  const committer = req.body?.committer || 'Help Editor';

  try {
    // Get the current file SHA (required for updates)
    const current = await ghApi('GET', `/repos/${REPO_OWNER}/${REPO_NAME}/contents/${FILE_PATH}?ref=${BRANCH}`, null, token);
    const sha = current.sha;

    // Commit the updated file
    const content = Buffer.from(html, 'utf-8').toString('base64');
    const result = await ghApi('PUT', `/repos/${REPO_OWNER}/${REPO_NAME}/contents/${FILE_PATH}`, {
      message: `Update ribbon-help.html via editor\n\nEdited by: ${committer}`,
      content,
      sha,
      branch: BRANCH
    }, token);

    context.res = {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
      body: { success: true, commitSha: result.commit?.sha }
    };
  } catch (err) {
    context.log.error('GitHub API error:', err.message);
    context.res = {
      status: 502,
      body: { error: 'GitHub API failed', details: err.message }
    };
  }
};

function ghApi(method, path, body, token) {
  return new Promise((resolve, reject) => {
    const data = body ? JSON.stringify(body) : null;
    const options = {
      hostname: 'api.github.com',
      path,
      method,
      headers: {
        'Authorization': `Bearer ${token}`,
        'User-Agent': 'CTR-Help-Editor',
        'Accept': 'application/vnd.github+json',
        'X-GitHub-Api-Version': '2022-11-28'
      }
    };
    if (data) {
      options.headers['Content-Type'] = 'application/json';
      options.headers['Content-Length'] = Buffer.byteLength(data);
    }

    const req = https.request(options, (res) => {
      let chunks = [];
      res.on('data', c => chunks.push(c));
      res.on('end', () => {
        const raw = Buffer.concat(chunks).toString();
        try {
          const json = JSON.parse(raw);
          if (res.statusCode >= 200 && res.statusCode < 300) resolve(json);
          else reject(new Error(`${res.statusCode}: ${json.message || raw}`));
        } catch {
          reject(new Error(`${res.statusCode}: ${raw}`));
        }
      });
    });
    req.on('error', reject);
    if (data) req.write(data);
    req.end();
  });
}
