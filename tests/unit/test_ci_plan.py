import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

# Keep unittest discovery ahead of the same-named tools/test_stands.py.
sys.path.append(str(Path(__file__).resolve().parents[2]/'tools'))
import ci_plan as plan
import ci_release as release


class WorkflowTests(unittest.TestCase):
    def test_preview_cannot_publish(self):
        with patch.dict(os.environ, GITHUB_EVENT_NAME='push', GITHUB_REPOSITORY=plan.REPO,
                        GITHUB_REF='refs/heads/codex/ci-preview'):
            self.assertEqual(plan.plan('push', 'sha', {}), 'full')
            for action in ('seal', 'preview'):
                release.authorize(action, 'sha', {})
            for action in ('publish', 'resolve', 'download'):
                with self.assertRaisesRegex(ValueError, 'Read-only'):
                    release.authorize(action, 'sha', {})

    def test_transferred_artifact(self):
        with patch.dict(os.environ, EXPECTED_DIGEST='original'), \
                patch.object(release,'fingerprint',side_effect=['original','modified']):
            release.verify_transfer('sha')
            with self.assertRaisesRegex(ValueError,'digest'):
                release.verify_transfer('sha')

    def test_scope(self):
        for paths, result in [
            (['README.md','docs/help.ru.md'],'docs'),
            (['src/gui/StandsUi.cs'],'gui'),
            (['tests/unit/test_change.py'],'unit'),
            (['src/gui/Dialog.cs','src/backend/network.py'],'full'),
            (['tools/build.py'],'full'), (['.github/workflows/check.yml'],'full'),
            (['unknown'],'full'), ([], 'full')]:
            self.assertEqual(plan.scope(paths), result)

    def test_docs(self):
        with tempfile.TemporaryDirectory() as folder:
            root=Path(folder).resolve()
            (root/'README.md').write_text('[a](test.md) [b](#part)')
            with self.assertRaises(ValueError):
                plan.check_docs(['README.md'], root)
            (root/'test.md').write_text('ok')
            plan.check_docs(['README.md'], root)

    def test_dispatch(self):
        sha='a'*40
        inputs=dict(source_sha=sha,build='23')
        with patch.dict(os.environ,GITHUB_REPOSITORY=plan.REPO,GITHUB_REF='refs/heads/'+plan.BRANCH):
            plan.validate_dispatch(inputs,sha,'1.2.3-alpha.10',23)
            for bad in [dict(inputs,build='22'),dict(inputs,source_sha='b'*40)]:
                with self.assertRaises(ValueError):
                    plan.validate_dispatch(bad,sha,'1.2.3-alpha.10',23)
            with patch.dict(os.environ,GITHUB_REF='refs/heads/main'):
                with self.assertRaises(ValueError):
                    plan.validate_dispatch(inputs,sha,'1.2.3-alpha.10',23)

    def test_reuse_only_completed_release_for_same_sha(self):
        sha='b'*40
        row=dict(head_sha=sha,head_branch=plan.BRANCH,head_repository=dict(full_name=plan.REPO),
                 event='workflow_dispatch',conclusion='success',path='.github/workflows/check.yml',id=22)
        jobs=[dict(name=n,conclusion='success') for n in ('windows','candidate','publish')]
        with patch.dict(os.environ,GITHUB_REPOSITORY=plan.REPO,GITHUB_REF='refs/heads/main'):
            for changed,steps,result in [({},jobs,'verified'),({},jobs[:2],'full'),
                                         (dict(head_sha='a'*40),jobs,'full'),
                                         (dict(event='push'),jobs,'full')]:
                with patch.object(plan,'api',side_effect=[dict(workflow_runs=[dict(row,**changed)]),dict(jobs=steps)]):
                    self.assertEqual(plan.plan('push',sha,{}),result)

    def test_previous_build_is_not_pinned(self):
        version='1.2.3-alpha.11'
        url=f'https://github.com/{plan.REPO}/releases/download/v{version}/QemuM-{version}-build.8-app.zip'
        feed=dict(version=version,build=8,channel='alpha',url=url,sha256='d'*64)
        self.assertEqual(release.previous(feed,version,11),[url,'d'*64])
        for bad in [dict(feed,url='https://example.org'),dict(feed,sha256=''),dict(feed,channel='other')]:
            with self.assertRaises(ValueError):
                release.previous(bad,version,11)
        with self.assertRaises(ValueError):
            release.previous(feed,version,8)

    def test_roadmap_upgrade(self):
        for old, new in [('0.1.0-alpha.7', '0.1.0-alpha.8'), ('0.1.0-alpha.8', '0.2.0'),
                         ('0.9.0', '0.10.0'), ('1.0.0-rc.2', '1.0.0')]:
            url = f'https://github.com/{plan.REPO}/releases/download/v{old}/QemuM-{old}-build.14-app.zip'
            feed = dict(version=old, build=14, channel='alpha', url=url, sha256='d'*64)
            self.assertEqual(release.previous(feed, new, 15), [url, 'd'*64])
            self.assertLess(release.version_key(old), release.version_key(new))

    def test_candidate_tampering(self):
        with tempfile.TemporaryDirectory() as folder:
            root=Path(folder)
            file=root/'app.zip'
            file.write_bytes(b'checked')
            value=release.fingerprint('sha',root)
            self.assertNotEqual(value,release.fingerprint('other',root))
            file.write_bytes(b'changed')
            self.assertNotEqual(value,release.fingerprint('sha',root))

    def test_refuse_before_write(self):
        with patch.dict(os.environ,EXPECTED_DIGEST='zip',EXPECTED_CHANNEL='old'), \
                patch.object(release,'fingerprint',side_effect=['bad','zip']), \
                patch.object(release,'check_refs',return_value='new'), \
                patch.object(release.subprocess,'run') as command:
            for reason in ('digest','channel'):
                with self.assertRaisesRegex(ValueError,reason):
                    release.publish('sha')
            command.assert_not_called()
