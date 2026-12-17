"""Public QemuM versions, ordered identically to UpdateCore.Version."""
import re

BRIDGE = '0.1.0-alpha.8'
NUMBER = r'(0|[1-9][0-9]{0,5})'
VERSION_PATTERN = re.compile(
    rf'{NUMBER}\.{NUMBER}\.{NUMBER}(?:-(alpha|beta|rc)\.([1-9][0-9]{{0,5}}))?')


def version_key(value):
    match = VERSION_PATTERN.fullmatch(value)
    if not match:
        raise ValueError('Unsupported QemuM version')
    major, minor, patch, stage, sequence = match.groups()
    return (int(major), int(minor), int(patch),
            ('alpha', 'beta', 'rc', None).index(stage), int(sequence or 0))
