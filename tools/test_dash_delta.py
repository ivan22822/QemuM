"""Small cross-platform regression set for changed slot keys and journal writes."""
from contextlib import ExitStack,nullcontext
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT=Path(__file__).resolve().parents[1]
sys.path[:0]=[str(ROOT/'src/backend'),str(ROOT/'tests/unit')]

CASES=['test_dash_net',
       'test_nic_operations.OperationTests.test_remove_owned_only',
       'test_nic_operations.OperationTests.test_reject_stale_or_invalid',
       'test_nic_operations.OperationTests.test_foreign_claim_cannot_be_committed',
       'test_nic_remove.Remove.test_reopen_and_cleanup_once',
       'test_nic_remove.Remove.test_late_cleanup_preserves_new_owner',
       'test_nic_options.NicOptionsTests.test_preview_identity_and_recovery_precedence']

if __name__=='__main__':
    with ExitStack() as stack:
        if sys.platform!='win32':
            print('Synthetic Windows mutexes only. Real temp files and loopback reservations.',flush=True)
            stack.enter_context(patch.object(tempfile,'tempdir',str(Path(tempfile.gettempdir()).resolve())))
            for module in ('vm_stands','vm_stand_runtime','vm_runtime'):
                stack.enter_context(patch(module+'.vm_lock',side_effect=lambda *a:nullcontext()))
        suite=unittest.defaultTestLoader.loadTestsFromNames(sys.argv[1:] or CASES)
        sys.exit(not unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful())
