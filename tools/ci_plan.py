"""Select a conservative CI scope. No GitHub writes."""
import json
import os
from pathlib import Path
import re
from release_version import VERSION_PATTERN
import subprocess
from urllib.parse import unquote

ROOT = Path(__file__).resolve().parents[1]
REPO = 'ivan22822/QemuM'
BRANCH = 'codex/release-alpha'


def api(path):
    return json.loads(subprocess.check_output(
        ['gh', 'api', 'repos/' + REPO + '/' + path], timeout=30))


def output(key, value):
    with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf8') as f:
        print(f'{key}={value}', file=f)


def summary(line):
    print(line)
    with open(os.environ['GITHUB_STEP_SUMMARY'], 'a', encoding='utf8') as f:
        print(line, file=f)


def validate_dispatch(inputs, sha, version, build):
    if (os.environ['GITHUB_REPOSITORY'] != REPO or os.environ['GITHUB_REF'] != 'refs/heads/'+BRANCH
            or not re.fullmatch('[a-f0-9]{40}', sha) or inputs.get('source_sha') != sha
            or not VERSION_PATTERN.fullmatch(version)
            or build <= 0 or inputs.get('build') != str(build)):
        raise ValueError('Expected exact release branch, SHA, version and build')


def scope(paths):
    if not paths:
        return 'full'
    groups = set()
    for path in paths:
        if re.fullmatch(r'(?:README(?:\.[\w-]+)?|docs/[^\\]+)\.md', path):
            groups.add('docs')
        elif re.fullmatch(r'tests/unit/test_\w+\.py', path):
            groups.add('unit')
        elif re.fullmatch(r'src/gui/[\w.]+\.cs', path):
            groups.add('gui')
        else:
            return 'full'
    return next(iter(groups)) if len(groups) == 1 else 'full'


def check_docs(paths, root=ROOT):
    for name in paths:
        page = root / name
        if not page.is_file():
            raise ValueError('Review deleted document: '+name)
        body = page.read_text(encoding='utf-8-sig')
        if not body.strip():
            raise ValueError('Empty document: '+name)
        for link in re.findall(r'\]\(([^)\s]+)\)', body):
            if re.match(r'^(?:[\w+.-]+:|#|/)', link):
                continue
            target = (page.parent / unquote(re.split('[?#]', link)[0])).resolve()
            if not target.is_relative_to(root) or not target.exists():
                raise ValueError('Missing local link in '+name+': '+link)


def released(run, sha):
    return (run.get('head_sha') == sha and run.get('head_branch') == BRANCH
            and run.get('head_repository', {}).get('full_name') == REPO
            and run.get('event') == 'workflow_dispatch' and run.get('conclusion') == 'success'
            and run.get('path') == '.github/workflows/check.yml')


def plan(event, sha, payload):
    if event == 'push' and os.environ.get('GITHUB_REF') == 'refs/heads/codex/ci-preview':
        return 'full'
    if event == 'workflow_dispatch':
        from release import VERSION, BUILD_NUMBER
        validate_dispatch(payload['inputs'], sha, VERSION, BUILD_NUMBER)
        return 'full'
    try:
        if (event == 'push' and os.environ['GITHUB_REF'] == 'refs/heads/main'
                and os.environ['GITHUB_REPOSITORY'] == REPO):
            runs = api('actions/workflows/check.yml/runs?event=workflow_dispatch&head_sha='+sha)['workflow_runs']
            for run in runs:
                if released(run, sha):
                    jobs = api('actions/runs/'+str(run['id'])+'/jobs')['jobs']
                    if {'windows','candidate','publish'} <= {j['name'] for j in jobs if j['conclusion']=='success'}:
                        return 'verified'
        base = payload['pull_request']['base']['sha'] if event == 'pull_request' else payload['before']
        if not re.fullmatch('[a-f0-9]{40}', base) or base == '0'*40:
            return 'full'
        raw = subprocess.check_output(['git', 'diff', '--name-only', '--no-renames', '-z', base, sha],
                                      cwd=ROOT, timeout=30)
        paths = raw.decode('utf8').strip('\0').split('\0')
    except (OSError, KeyError, TypeError, ValueError, subprocess.SubprocessError):
        return 'full'
    mode = scope(paths)
    if mode == 'docs':
        if any(not (ROOT / p).is_file() for p in paths):
            return 'full'
        check_docs(paths)
    return mode


if __name__ == '__main__':
    commit = os.environ['GITHUB_SHA']
    data = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_bytes())
    mode = plan(os.environ['GITHUB_EVENT_NAME'], commit, data)
    output('mode', mode)
    summary(f'QemuM · {commit} · {mode}')
