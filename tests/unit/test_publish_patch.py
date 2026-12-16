import sys, unittest
from pathlib import Path
sys.path.append(str(Path(__file__).resolve().parents[2]/'tools'))
from publish_patch import ci_ready, archived_metadata
class PublicationChecks(unittest.TestCase):
    def test_release_cleanup_preserves_live_feeds_packages_and_installers(self):
        for name in ('update-build.1.json','update-before-build.3.json','SHA256SUMS-build.2.txt','SHA256SUMS-before-build.1.txt'):
            self.assertTrue(archived_metadata(name), name)
        for name in ('update.json','SHA256SUMS.txt','QemuM-0.1.0-alpha.7-app.zip','QemuM-0.1.0-alpha.7-build.1-app.zip','QemuM-0.1.0-alpha.7-Setup.exe','QemuM.exe','QemuM-Refresh.exe','update-build.4.json.extra','../update-build.4.json'):
            self.assertFalse(archived_metadata(name), name)
    def setUp(self):
        self.env = dict(GITHUB_ACTIONS='true', GITHUB_SHA='tested', GITHUB_JOB='publish', GITHUB_RUN_ID='123')
        url='https://github.com/ivan22822/QemuM/actions/runs/123/job/'
        self.ok = dict(name='windows', status='completed', conclusion='success',head_sha='tested',details_url=url+'2')
        self.package = dict(self.ok,name='candidate',details_url=url+'3')
        self.own = dict(name='publish', status='in_progress', conclusion=None, details_url=url+'4')
    def test_completed_ci_is_required(self):
        self.assertFalse(ci_ready([], 'tested', {}))
        self.assertTrue(ci_ready([self.ok], 'tested', {}))
        self.assertFalse(ci_ready([dict(self.ok, conclusion='failure')], 'tested', {}))
    def test_only_own_publication_job_can_be_pending(self):
        self.assertTrue(ci_ready([self.ok, self.package, self.own], 'tested', self.env))
        self.assertFalse(ci_ready([self.ok, self.own], 'tested', self.env))
        for change in (dict(head_sha='other'),dict(details_url='other'),dict(conclusion='skipped'),dict(conclusion='failure')):
            self.assertFalse(ci_ready([self.ok,dict(self.package,**change),self.own], 'tested', self.env))
        self.assertFalse(ci_ready([self.own], 'tested', self.env))
        self.assertFalse(ci_ready([self.ok, self.package, dict(self.own, name='other')], 'tested', self.env))
    def test_wrong_commit_run_and_external_process_are_rejected(self):
        checks=[self.ok, self.package, self.own]
        self.assertFalse(ci_ready(checks, 'other', self.env))
        self.assertFalse(ci_ready(checks, 'tested', dict(self.env, GITHUB_RUN_ID='456')))
        self.assertFalse(ci_ready(checks, 'tested', {}))

class CumulativeChecks(unittest.TestCase):
    def test_multiple_builds_and_missing_or_changed_assets(self):
        import tempfile
        from ci_release import verify_assets, VERSION, hash_file
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            package = 'build.11.zip'
            assets = {}
            rows = ['0'*64+'  build.1.zip']
            for name in (package, 'update.json', f'QemuM-{VERSION}-Setup.exe',
                         'QemuM.exe', 'QemuM-Refresh.exe'):
                path = root/(f'QemuM-{VERSION}-app.zip' if name == package else name)
                path.write_bytes(name.encode())
                assets[name] = 'sha256:'+hash_file(path)
                rows.append(hash_file(path)+'  '+name)
            manifest = root/'published-SHA256SUMS.txt'
            (root/'SHA256SUMS.txt').write_bytes(chr(10).join(rows[1:]).encode())
            manifest.write_bytes(chr(10).join(rows).encode())
            assets['SHA256SUMS.txt'] = 'sha256:'+hash_file(manifest)
            verify_assets(assets, package, root)
            for name in assets:
                with self.assertRaises(ValueError):
                    verify_assets(dict(assets, **{name:'bad'}), package, root)
            for bad in (rows[:-1], rows+[rows[-1]]):
                manifest.write_bytes(chr(10).join(bad).encode())
                assets['SHA256SUMS.txt'] = 'sha256:'+hash_file(manifest)
                with self.assertRaises(ValueError):
                    verify_assets(assets, package, root)
