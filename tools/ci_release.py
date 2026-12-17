"""Inputs, integrity and short receipt for the manual alpha release workflow."""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import urllib.request
import zipfile

from ci_plan import api, output, summary, validate_dispatch, REPO, BRANCH
from release import VERSION, BUILD_NUMBER, ROOT, OUT, hash_file
from publish_patch import CHANNEL_BRANCH
from release_version import BRIDGE, version_key

INPUTS = ROOT / 'build/release-inputs'


def channel_at(sha, name='current.json'):
    meta = api('contents/'+name+'?ref='+sha)
    return json.loads(base64.b64decode(meta['content']))


def previous(feed, version, number):
    build = feed.get('build')
    if (feed.get('channel') != 'alpha' or version_key(feed['version']) > version_key(version)
            or type(build) is not int or not 0 < build < number):
        raise ValueError('Need an earlier published build')
    version = feed['version']
    url = f'https://github.com/{REPO}/releases/download/v{version}/QemuM-{version}-build.{build}-app.zip'
    if feed['url'] != url or not re.fullmatch('[a-f0-9]{64}', feed['sha256']):
        raise ValueError('Invalid update metadata')
    return [url, feed['sha256']]


def check_refs(sha):
    if api('git/ref/heads/'+BRANCH)['object']['sha'] != sha:
        raise ValueError('Candidate moved')
    base = api('git/ref/heads/main')['object']['sha']
    if api('compare/'+base+'...'+sha+'?per_page=1')['status'] not in ('ahead', 'identical'):
        raise ValueError('Candidate does not contain main')
    return api('git/ref/heads/'+CHANNEL_BRANCH)['object']['sha']


def resolve(sha):
    channel = check_refs(sha)
    name = 'alpha.json' if VERSION == BRIDGE else 'current.json'
    prior = previous(channel_at(channel, name), VERSION, BUILD_NUMBER)
    setup = (ROOT / 'src/launcher/Setup.cs').read_text('utf-8-sig')
    url = re.search(r'PythonUrl="(https://www\.python\.org/ftp/python/[^"]+)"', setup)[1]
    digest = re.search(r'PythonHash="([a-f0-9]{64})"', setup)[1]
    INPUTS.mkdir(parents=True, exist_ok=True)
    (INPUTS/'inputs.json').write_text(json.dumps({'python.zip':[url,digest], 'previous.zip':prior}), 'utf8')
    output('python_hash', digest)
    output('channel', channel)


def download():
    items = json.loads((INPUTS/'inputs.json').read_bytes())
    for name in ('python.zip','previous.zip'):
        url, digest = items[name]
        dest = INPUTS/name
        if dest.exists() and hash_file(dest) == digest:
            continue
        with urllib.request.urlopen(url, timeout=90) as response:
            data = response.read(32*1024*1024+1)
        if len(data) > 32*1024*1024 or hashlib.sha256(data).hexdigest() != digest:
            raise ValueError('Invalid release input: '+name)
        dest.write_bytes(data)
    with zipfile.ZipFile(INPUTS/'previous.zip') as archive:
        (INPUTS/'previous.exe').write_bytes(archive.read('QemuM.Update.exe'))


def fingerprint(sha, folder=OUT):
    files = {f.relative_to(folder).as_posix():hash_file(f)
             for f in folder.rglob('*') if f.is_file()}
    if not files:
        raise ValueError('Missing candidate')
    return hashlib.sha256(json.dumps([sha,files],sort_keys=True).encode()).hexdigest()


def verify_transfer(sha):
    if fingerprint(sha) != os.environ['EXPECTED_DIGEST']:
        raise ValueError('Candidate digest mismatch')


def publish(sha):
    verify_transfer(sha)
    if check_refs(sha) != os.environ['EXPECTED_CHANNEL']:
        raise ValueError('Update channel moved. Reconcile before retrying.')
    subprocess.run([sys.executable, str(ROOT/'tools/publish_patch.py'), '--commit',sha,
                    '--publish','--installer'],check=True)
    receipt = json.loads((OUT/'publication.json').read_bytes())
    channel = api('git/ref/heads/'+CHANNEL_BRANCH)['object']['sha']
    feed = json.loads((OUT/'update.json').read_bytes())
    if channel != receipt['channel_commit'] or channel_at(channel) != feed:
        raise ValueError('Reconcile published channel')
    legacy = channel_at(channel, 'alpha.json')
    if legacy['version'] != BRIDGE or (VERSION == BRIDGE and legacy != feed):
        raise ValueError('Reconcile legacy update channel')
    assets = {x['name']:x['digest'] for x in api('releases/tags/v'+VERSION)['assets']}
    verify_assets(assets, receipt['package'], OUT)


def verify_assets(assets, package, directory):
    # The sixth asset authenticates the other five and cannot list itself.
    manifest = directory/'published-SHA256SUMS.txt'
    if assets.get('SHA256SUMS.txt') != 'sha256:'+hash_file(manifest):
        raise ValueError('Reconcile published asset SHA256SUMS.txt')
    sums = {}
    for line in manifest.read_text(encoding='ascii').splitlines():
        digest, name = line.split('  ', 1)
        if name in sums or not re.fullmatch('[0-9a-f]{64}', digest):
            raise ValueError('Invalid cumulative checksum entry')
        sums[name] = digest
    for name in (package, 'update.json', f'QemuM-{VERSION}-Setup.exe',
                 'QemuM.exe', 'QemuM-Refresh.exe'):
        local = f'QemuM-{VERSION}-app.zip' if name == package else name
        digest = hash_file(directory/local)
        if assets.get(name) != 'sha256:'+digest or sums.get(name) != digest:
            raise ValueError('Reconcile published asset '+name)


def status(sha):
    data = dict(source=sha, version=VERSION, build=BUILD_NUMBER, publication=os.environ['RELEASE_RESULT'],
                main='verify separately', run=os.environ['GITHUB_RUN_ID'])
    for filename, fields in [('update.json',('sha256','url')),('publication.json',('release','channel_commit'))]:
        if (OUT/filename).is_file():
            source = json.loads((OUT/filename).read_bytes())
            data.update({k:source[k] for k in fields})
    path = ROOT/'build/release-status.json'
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_text(json.dumps(data,indent=2),encoding='utf8')
    summary('~~~json\n'+json.dumps(data,indent=2)+'\n~~~')


def authorize(action, sha, event):
    if (os.environ['GITHUB_EVENT_NAME'] == 'push'
            and os.environ['GITHUB_REF'] == 'refs/heads/codex/ci-preview'
            and os.environ['GITHUB_REPOSITORY'] == REPO):
        if action not in ('seal', 'preview'):
            raise ValueError('Read-only preview')
        return
    if os.environ['GITHUB_EVENT_NAME'] != 'workflow_dispatch':
        raise ValueError('Manual dispatch required')
    validate_dispatch(event['inputs'], sha, VERSION, BUILD_NUMBER)


if __name__ == '__main__':
    sha = os.environ['GITHUB_SHA']
    event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_bytes())
    action = sys.argv[1]
    authorize(action, sha, event)
    if action == 'resolve':
        resolve(sha)
    elif action == 'download':
        download()
    elif action == 'seal':
        output('digest',fingerprint(sha))
        output('artifact',f"candidate-{sha}-{os.environ['GITHUB_RUN_ATTEMPT']}")
    elif action == 'preview':
        verify_transfer(sha)
        summary(f'Preview · {sha} · {VERSION} build {BUILD_NUMBER} · transfer verified · no publication')
    elif action == 'publish':
        publish(sha)
    elif action == 'status':
        status(sha)
    else:
        raise ValueError(action)
