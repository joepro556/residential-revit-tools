const https = require('https');

const REPO_OWNER = 'Bimaire';
const REPO_NAME = 'CT-Revit';
const HELP_DIR = 'deploy/help';
const BRANCH = 'master';

const ALLOWED_FOLDERS = ['icons', 'img'];
const IMAGE_EXT = ['png', 'jpg', 'jpeg', 'gif', 'svg', 'webp'];

module.exports = async function (context, req) {
  const token = process.env.GITHUB_PAT;
  if (!token) {
    context.res = { status: 500, body: { error: 'GITHUB_PAT not configured' } };
    return;
  }

  const folder = (req.query?.folder || 'icons').toLowerCase();
  if (!ALLOWED_FOLDERS.includes(folder)) {
    context.res = { status: 400, body: { error: `Invalid folder. Allowed: ${ALLOWED_FOLDERS.join(', ')}` } };
    return;
  }

  const repoPath = `${HELP_DIR}/${folder}`;

  try {
    const items = await ghApi('GET', `/repos/${REPO_OWNER}/${REPO_NAME}/contents/${repoPath}?ref=${BRANCH}`, null, token);
    const files = (Array.isArray(items) ? items : [])
      .filter(it => it.type === 'file')
      .map(it => it.name)
      .filter(name => {
        const ext = name.split('.').pop().toLowerCase();
        return IMAGE_EXT.includes(ext);
      })
      .sort((a, b) => a.localeCompare(b));

    context.res = {
      status: 200,
      headers: {
        'Content-Type': 'application/json',
        'Cache-Control': 'no-cache'
      },
      body: { folder, files }
    };
  } catch (err) {
    if (String(err.message).startsWith('404')) {
      // Folder doesn't exist yet — return empty
      context.res = { status: 200, body: { folder, files: [] } };
      return;
    }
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
          const json = raw ? JSON.parse(raw) : {};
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
