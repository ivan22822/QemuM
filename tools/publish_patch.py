"""Publish a verified candidate via Source checks."""
import base64
from release_version import BRIDGE, version_key
import argparse
import hashlib
import json
import os
import re
import subprocess
import urllib.error
import urllib.request

from release import ROOT, OUT, VERSION, BUILD_NUMBER, hash_file

REPOSITORY = 'repos/ivan22822/QemuM'
CHANNEL_BRANCH = 'codex/alpha-update-channel'



def ci_ready(checks, commit, environment=None):
    environment = os.environ if environment is None else environment
    def completed(item):
        return item['status'] == 'completed' and item['conclusion'] in ('success', 'neutral', 'skipped')
    def own_publication_job(item):
        run = environment.get('GITHUB_RUN_ID', '')
        return (environment.get('GITHUB_ACTIONS') == 'true' and environment.get('GITHUB_SHA') == commit
                and environment.get('GITHUB_JOB') == 'publish'
                and run.isdigit() and item.get('name') == 'publish'
                and item['status'] == 'in_progress'
                and item.get('details_url', '').startswith('https://github.com/ivan22822/QemuM/actions/runs/'+run+'/job/'))
    if environment.get('GITHUB_ACTIONS') == 'true':
        prefix = 'https://github.com/ivan22822/QemuM/actions/runs/'+environment.get('GITHUB_RUN_ID','')+'/job/'
        passed = {c['name'] for c in checks if completed(c) and c['conclusion']=='success'
                  and c.get('head_sha')==commit and c.get('details_url','').startswith(prefix)}
        if not {'windows','candidate'} <= passed or not any(map(own_publication_job,checks)):
            return False
    return any(completed(item) and item['conclusion']=='success' for item in checks) and all(completed(item) or own_publication_job(item) for item in checks)


def archived_metadata(name):
    return re.fullmatch(r'(?:update-(?:before-)?build\.\d+\.json|SHA256SUMS-(?:before-)?build\.\d+\.txt)', name) is not None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--commit', required=True, help='exact tested full source commit')
    parser.add_argument('--publish', action='store_true', help='perform GitHub writes')
    parser.add_argument('--installer', action='store_true', help='also refresh the installer and bootstrap downloads')
    args = parser.parse_args()
    git = lambda *parts: subprocess.check_output(['git', '-C', str(ROOT), *parts], text=True).strip()
    if git('rev-parse', 'HEAD') != args.commit or git('status', '--porcelain'):
        raise RuntimeError('Commit must be current and the tracked checkout must be clean')
    subprocess.run([__import__('sys').executable, str(ROOT/'tools/audit_release.py')] + ([] if args.installer else ['--patch']), check=True)
    feed = json.loads((OUT/'update.json').read_text(encoding='utf-8'))
    if BUILD_NUMBER <= 0 or feed.get('build') != BUILD_NUMBER:
        raise RuntimeError('A positive, matching patch build is required')
    package = OUT/f'QemuM-{VERSION}-app.zip'
    package_name = f'QemuM-{VERSION}-build.{BUILD_NUMBER}-app.zip'
    expected_url = f'https://github.com/ivan22822/QemuM/releases/download/v{VERSION}/{package_name}'
    if feed['url'] != expected_url or feed['sha256'] != hash_file(package):
        raise RuntimeError('Unexpected feed URL or hash')
    plan = {'source_commit': args.commit, 'version': VERSION, 'build': BUILD_NUMBER,
            'channel_branch': CHANNEL_BRANCH, 'existing_release': None,
            'package': package_name, 'new_release': True, 'merge_main': False}
    print(json.dumps(plan, indent=2), flush=True)
    if not args.publish:
        return
    token = os.environ.get('GH_TOKEN') or os.environ.get('GITHUB_TOKEN')
    if not token:
        credential = subprocess.run(['git', 'credential', 'fill'], input='protocol=https\nhost=github.com\n\n',
                                    capture_output=True, text=True, check=True, timeout=30)
        fields = dict(line.split('=', 1) for line in credential.stdout.splitlines() if '=' in line)
        token = fields['password']
    headers = {'Authorization': 'Bearer '+token,
               'Accept': 'application/vnd.github+json', 'User-Agent': 'QemuM-patch-publisher'}

    def api(path, method='GET', body=None, content=None):
        url = path if path.startswith('https://') else 'https://api.github.com/'+REPOSITORY+'/'+path
        options = dict(headers)
        payload = None
        if body is not None:
            payload = json.dumps(body).encode('utf-8'); options['Content-Type'] = 'application/json'
        if content is not None:
            payload = content; options['Content-Type'] = 'application/octet-stream'
        with urllib.request.urlopen(urllib.request.Request(url, headers=options, data=payload, method=method), timeout=90) as response:
            return None if response.status == 204 else json.load(response)

    response = api('commits/'+args.commit+'/check-runs?per_page=100')
    checks = response['check_runs']
    if response['total_count'] != len(checks):
        raise RuntimeError('Incomplete check list')
    if not ci_ready(checks, args.commit):
        raise RuntimeError('Successful GitHub CI for the exact commit is required')
    if not args.installer or os.environ.get('GITHUB_JOB') != 'publish':
        raise RuntimeError('A full manual workflow release is required')
    old = api('git/ref/heads/'+CHANNEL_BRANCH)['object']['sha']
    if old != os.environ['EXPECTED_CHANNEL']:
        raise RuntimeError('Channel moved')

    def metadata(name):
        item = api('contents/'+name+'?ref='+old)
        return base64.b64decode(item['content'])

    legacy = metadata('alpha.json')
    prior = json.loads(legacy if VERSION == BRIDGE else metadata('current.json'))
    if VERSION != BRIDGE and json.loads(legacy)['version'] != BRIDGE:
        raise RuntimeError('Bridge release is missing')
    if version_key(prior['version']) >= version_key(VERSION) or prior['build'] >= BUILD_NUMBER:
        raise RuntimeError('A new version and a new build are required')
    tag = 'v'+VERSION
    title = {BRIDGE: 'Обновление загрузчика', '0.2.0': 'Сеть работающих ВМ'}.get(VERSION)
    name = 'QemuM '+VERSION+(' — '+title if title else '')
    try:
        api('git/ref/tags/'+tag)
    except urllib.error.HTTPError as error:
        if error.code != 404:
            raise
    else:
        raise RuntimeError('Tag already exists. Reconcile publication before continuing.')
    drafts = [row for row in api('releases?per_page=100') if row['tag_name'] == tag]
    if drafts:
        release = drafts[0]
        if len(drafts) != 1 or not release['draft'] or release['target_commitish'] != args.commit:
            raise RuntimeError('Conflicting release')
    else:
        release = api('releases', 'POST', dict(tag_name=tag, target_commitish=args.commit,
                      name=name, draft=True, prerelease='-' in VERSION))
    assets = {item['name']: item for item in release['assets']}

    def upload(name, content):
        digest = 'sha256:'+hashlib.sha256(content).hexdigest()
        item = assets.get(name)
        if item is None:
            item = api(release['upload_url'].split('{')[0]+'?name='+name, 'POST', content=content)
            assets[name] = item
        if item.get('digest') != digest or item['size'] != len(content):
            raise RuntimeError('Published asset mismatch: '+name)
        print('Verified asset: '+name, flush=True)
        return item

    payload = package.read_bytes()
    upload(package_name, payload)
    feed_bytes = (OUT/'update.json').read_bytes()
    for name in [f'QemuM-{VERSION}-Setup.exe', 'QemuM.exe', 'QemuM-Refresh.exe']:
        upload(name, (OUT/name).read_bytes())
    upload('update.json', feed_bytes)
    expected = {package_name, f'QemuM-{VERSION}-Setup.exe', 'QemuM.exe', 'QemuM-Refresh.exe',
                'update.json', 'SHA256SUMS.txt'}
    if set(assets) - expected:
        raise RuntimeError('Unexpected draft assets')
    sums_bytes = ''.join(item['digest'].split(':', 1)[1]+'  '+name+'\n'
                         for name, item in sorted(assets.items())
                         if item.get('digest') and name != 'SHA256SUMS.txt').encode('ascii')
    upload('SHA256SUMS.txt', sums_bytes)
    (OUT/'published-SHA256SUMS.txt').write_bytes(sums_bytes)
    if args.installer:
        body = ('## QemuM '+VERSION+' · сборка '+str(BUILD_NUMBER)+'\n\n'
                '[**Установить QemuM для Windows x64**](https://github.com/ivan22822/QemuM/releases/download/v'+VERSION+'/QemuM-'+VERSION+'-Setup.exe)\n\n'
                'Для существующей установки: **Сервис → Обновления**.\n\n'
                '[Пакет обновления — сборка '+str(BUILD_NUMBER)+']('+expected_url+') · '
                '[Контрольные суммы](https://github.com/ivan22822/QemuM/releases/download/v'+VERSION+'/SHA256SUMS.txt)\n\n'
                'Установщик содержит ту же сборку, что и канал обновлений. Старые ZIP сохранены для действующих ссылок.\n')
        if VERSION == BRIDGE:
            body += '\nПосле установки снова откройте «Сервис → Обновления» для перехода на 0.2.0 после её выхода.\n'
        if VERSION == '0.2.0':
            body += '\nНастройка сетевых карт работающих ВМ, VLAN, NAT и восстановление операций. Серия 0.x находится в разработке.\n'
        if VERSION == '0.2.1':
            body += '\nМеню «Параметры» стало короче. Сетевые карты работающих ВМ, перезагрузка и принудительная остановка доступны в дашборде.\n'
        if api('git/ref/heads/'+CHANNEL_BRANCH)['object']['sha'] != old:
            raise RuntimeError('Channel changed during upload')
        release = api('releases/'+str(release['id']), 'PATCH', {'body': body, 'draft': False})
    if release['draft'] or api('git/ref/tags/'+tag)['object']['sha'] != args.commit:
        raise RuntimeError('Verify published tag before advancing channel')
    published = {item['name']: item['digest'] for item in api('releases/tags/'+tag)['assets']}
    if published != {name: assets[name]['digest'] for name in expected}:
        raise RuntimeError('Published assets differ from verified draft')
    entries = {'current.json': feed_bytes, 'alpha.json': feed_bytes if VERSION == BRIDGE else legacy,
               'README.md': ('# QemuM update channel\n\nSources: '+args.commit+'\n').encode()}
    tree_items = [{'path': path, 'mode': '100644', 'type': 'blob', 'content': data.decode('utf8')}
                  for path, data in entries.items()]
    tree = api('git/trees', 'POST', {'tree': tree_items})
    commit = api('git/commits', 'POST', {'message': f'updates: publish {VERSION} build {BUILD_NUMBER}',
                 'tree': tree['sha'], 'parents': [old]})
    api('git/refs/heads/'+CHANNEL_BRANCH, 'PATCH', {'sha': commit['sha'], 'force': False})
    receipt = dict(plan, channel_commit=commit['sha'], release=release['html_url'])
    (OUT/'publication.json').write_text(json.dumps(receipt, indent=2), encoding='utf-8')
    print(json.dumps(receipt, indent=2))


if __name__ == '__main__':
    main()
