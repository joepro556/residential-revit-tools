const https = require('https');

const REPO_OWNER = 'Bimaire';
const REPO_NAME = 'CT-Revit';
const HELP_DIR = 'deploy/help';
const BRANCH = 'master';

const ALLOWED_EXT = ['png', 'jpg', 'jpeg', 'gif', 'svg', 'webp'];
const ALLOWED_FOLDERS = ['icons', 'img'];
const MAX_BYTES = 5 * 1024 * 1024; // 5 MB

module.exports = async function (context, req) {
  const token = process.env.GITHUB_PAT;
  if (!token) {
    context.res = { status: 500, body: { error: 'GITHUB_PAT not configured' } };
    return;
  }

  const filename = (req.body?.filename || '').trim();
  const contentB64 = req.body?.contentBase64;
  const overwrite = !!req.body?.overwrite;
  const committer = req.body?.committer || 'Help Editor';
  const folder = (req.body?.folder || 'icons').toLowerCase();

  if (!ALLOWED_FOLDERS.includes(folder)) {
    context.res = { status: 400, body: { error: `Invalid folder. Allowed: ${ALLOWED_FOLDERS.join(', ')}` } };
    return;
  }

  if (!filename || !contentB64) {
    context.res = { status: 400, body: { error: 'Missing filename or contentBase64' } };
    return;
  }

  // Sanitize filename — alphanumeric, dash, underscore, dot only
  const safeName = filename.replace(/[^a-zA-Z0-9._-]/g, '-').replace(/\.+/g, '.');
  if (!safeName || safeName.startsWith('.')) {
    context.res = { status: 400, body: { error: 'Invalid filename' } };
    return;
  }

  const ext = safeName.split('.').pop().toLowerCase();
  if (!ALLOWED_EXT.includes(ext)) {
    context.res = { status: 400, body: { error: `Unsupported extension: .${ext}. Allowed: ${ALLOWED_EXT.join(', ')}` } };
    return;
  }

  // Size check (base64 -> bytes)
  const approxBytes = Math.floor(contentB64.length * 0.75);
  if (approxBytes > MAX_BYTES) {
    context.res = { status: 413, body: { error: `File too large (${(approxBytes/1024/1024).toFixed(1)} MB). Max ${MAX_BYTES/1024/1024} MB.` } };
    return;
  }

  const repoPath = `${HELP_DIR}/${folder}/${safeName}`;

  try {
    // Check if file exists (need its SHA to update)
    let existingSha = null;
    try {
      const current = await ghApi('GET', `/repos/${REPO_OWNER}/${REPO_NAME}/contents/${repoPath}?ref=${BRANCH}`, null, token);
      existingSha = current.sha;
    } catch (err) {
      // 404 = doesn't exist, that's fine
      if (!String(err.message).startsWith('404')) throw err;
    }

    if (existingSha && !overwrite) {
      context.res = {
        status: 409,
        body: { error: 'File already exists', exists: true, filename: safeName }
      };
      return;
    }

    const payload = {
      message: `Upload ${folder} asset: ${safeName}\n\nUploaded by: ${committer}`,
      content: contentB64,
      branch: BRANCH
    };
    if (existingSha) payload.sha = existingSha;

    const result = await ghApi('PUT', `/repos/${REPO_OWNER}/${REPO_NAME}/contents/${repoPath}`, payload, token);

    context.res = {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
      body: {
        success: true,
        filename: safeName,
        folder,
        path: `${folder}/${safeName}`,
        commitSha: result.commit?.sha,
        replaced: !!existingSha
      }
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
