"""Audit Git-index file bytes without printing possible secrets or file contents."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess

ROOT = Path(__file__).resolve().parents[1]
DOCUMENTATION_PNGS = {
    'docs/screenshots/service.png': '67204c5b5b202353cf6b8a4c73b21b66b248f351cd8962e0b17b6be9ce56351c',
    'docs/screenshots/dashboard.png': '7e7748587362ed2dc9a0b14e8f9b71f31b6600d7aa1431ea5827e465594df016',
    'docs/screenshots/machine-settings.png': 'e267b4e6b35fbec21a5f1da2bf1e74bff41ce023a78e8849dec6d4cd8bcf87d8',
    'docs/screenshots/snapshots.png': 'a6e7fd3648b1ff0686f35f69d7e5239350b6a5254637279717680afc25e2a018',
    'docs/screenshots/stand-network.png': '6b29fe53de7f252adf5d8f262f808f2384df2285c75aeda556a0d1d734fa0449',
    'docs/screenshots/workspace.png': '97f6ebfac50487dae50e3b5f2eee30b35a02c0711d70656a1a762ef9836cd5d2',
}
FORBIDDEN_SUFFIXES = {'.exe', '.dll', '.pdb', '.iso', '.img', '.qcow', '.qcow2', '.vdi', '.vmdk',
    '.vhd', '.vhdx', '.raw', '.nvram', '.zip', '.7z', '.bak', '.log', '.pem', '.key', '.pfx', '.kdbx'}
FORBIDDEN_PARTS = {'machines', 'logs', 'backups', 'parameter-backups', 'runtime', 'snapshot-state', 'stands', 'build', 'dist',
    'releases', '__pycache__', 'node_modules', '.venv', 'sources', 'stand-runtime',
                   'data', 'downloads', 'staging', 'health', 'versions'}
LOCAL_AGENT_NAMES = {'agents.md', 'claude.md', 'gemini.md', '.cursorrules'}
LOCAL_AGENT_DIRS = {'.agent-notes', '.agents', '.claude', '.codex', '.cursor', '.gemini'}
LOCAL_AGENT_PATHS = {
    '.github/copilot-instructions.md',
    'docs/chat-routing.md',
    'docs/model-routing.md',
    'docs/task-template.md',
    'docs/workflow-optimization-report.md',
    'docs/workflow.md',
    'docs/working-context.md',
}
SECRETS = [
    re.compile(rb'-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----'),
    re.compile(rb'\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})\b'),
    re.compile(rb'\bAKIA[0-9A-Z]{16}\b'),
    re.compile(rb'https?://[^\s/@:]+:[^\s/@]+@'),
    re.compile(rb'(?i)\b(?:api[_-]?key|access[_-]?token|client[_-]?secret|password)\s*[:=]\s*["\'][^"\'\r\n]{12,}["\']'),
]
PERSONAL_PATHS = re.compile(rb'(?i)(?:[a-z]:[\\/]+Users[\\/]+[^\\/\s"\']+|/'
                            rb'(?:home|Users)/[^/\s"\']+)')


def git(*args):
    return subprocess.check_output(['git', '-C', str(ROOT), *args])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--staged', action='store_true', required=True, help='inspect the full Git index')
    parser.parse_args()
    names = [name.decode('utf-8') for name in git('ls-files', '-z').split(b'\0') if name]
    findings, total = [], 0
    for name in names:
        path = Path(name)
        parts = {part.lower() for part in path.parts}
        relative_name = name.lower()
        if (path.name.lower() in LOCAL_AGENT_NAMES or parts & LOCAL_AGENT_DIRS
                or relative_name in LOCAL_AGENT_PATHS or relative_name.startswith('.github/instructions/')):
            findings.append(dict(path=name, category='local agent file'))
            continue
        if path.suffix.lower() in FORBIDDEN_SUFFIXES or parts & FORBIDDEN_PARTS or any(part.startswith(('.qemum-stage-','.qemum-external-')) for part in parts) or path.name.lower() in {
            'appearance.json', 'installation.json', 'manager-settings.json', 'launch-profiles.json', 'stand-library-ui.json', 'runtime.json', 'active.json', '.env'}:
            findings.append(dict(path=name, category='runtime/private/generated file'))
        if path.suffix.lower() == '.png' and name not in DOCUMENTATION_PNGS and not name.startswith('assets/visual-assets/'):
            findings.append(dict(path=name, category='unexpected image'))
        content = git('show', ':' + name)
        total += len(content)
        if path.suffix.lower() == '.png':
            if not content.startswith(b'\x89PNG\r\n\x1a\n'):
                findings.append(dict(path=name, category='invalid bundled PNG'))
            expected_hash = DOCUMENTATION_PNGS.get(name)
            if expected_hash and hashlib.sha256(content).hexdigest() != expected_hash:
                findings.append(dict(path=name, category='documentation screenshot checksum mismatch'))
            continue
        # Curated bundled font faces; all other binary files remain rejected.
        if path.suffix.lower() == '.ttf':
            fonts = {'assets/fonts/Unbounded-400.ttf': 'b5decd19a5fc6c5942c6c52a258384dbf99af09d1f082430f285b4402a5fc267', 'assets/fonts/Unbounded-500.ttf': '7ac0baee243b4d54ea0282ceb7e017a455f064462989620720215727e1b9129c', 'assets/fonts/Unbounded-600.ttf': '5d85f700bcc2a4be1b69c30c6d00c57f0d3848a505aceaaa1a22ba61ebc5b394', 'assets/fonts/Unbounded-700.ttf': '0587b7ea8407976e5feda03dcba410dde297fa203ae115eb1098d64186efef5c', 'assets/fonts/Unbounded-800.ttf': '2f1f467b85c320c52e054b6d937fc98b0b2e8319bd181f3857e3ab844255bf42', 'assets/fonts/Unbounded-900.ttf': '4e308d4d3fb0bef4a5507f4ba2443a65b1e865b2ffb04468997f7a154103a0b7'}
            if name not in fonts or hashlib.sha256(content).hexdigest() != fonts[name]:
                findings.append(dict(path=name, category='unrecognized curated bundled font'))
            continue
        if b'\0' in content:
            findings.append(dict(path=name, category='unexpected binary'))
            continue
        for pattern in SECRETS:
            if pattern.search(content):
                findings.append(dict(path=name, category='possible credential'))
        if PERSONAL_PATHS.search(content):
            findings.append(dict(path=name, category='personal absolute path'))
    catalog_name = 'assets/visual-assets/catalog.json'
    if catalog_name in names:
        catalog = json.loads(git('show', ':' + catalog_name))
        expected_pngs = {'assets/visual-assets/' + row['file'] for row in catalog}
        for name in names:
            if name.lower().endswith('.png') and name not in expected_pngs and name not in DOCUMENTATION_PNGS:
                findings.append(dict(path=name, category='image outside the curated logo catalogue'))
        for row in catalog:
            name = 'assets/visual-assets/' + row['file']
            if name not in names or hashlib.sha256(git('show', ':' + name)).hexdigest() != row['sha256']:
                findings.append(dict(path=name, category='bundled logo checksum mismatch'))
    print(json.dumps(dict(files=len(names), bytes=total, findings=findings), ensure_ascii=False, indent=2))
    return 1 if findings else 0


if __name__ == '__main__':
    raise SystemExit(main())
