"""Reserved switch port handshake, without Windows pipes or guests."""
import io
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tools'))
from test_nic_hotplug_live import verify_admission


OP = '00112233445566778899aabbccddeeff'
PROOF = bytes.fromhex('00000000 33221100 5544 7766 8899aabbccddeeff')


class Peer(io.BytesIO):
    def recv(self, size):
        return self.read(min(3, size))


class AdmissionTests(unittest.TestCase):
    def test_fragmented_proof_leaves_first_frame_intact(self):
        frame = bytes.fromhex('0000000e') + bytes(14)
        peer = Peer(PROOF + frame)
        verify_admission(peer, OP)
        self.assertEqual(peer.read(), frame)

    def test_wrong_operation(self):
        with self.assertRaisesRegex(RuntimeError, 'admission-mismatch'):
            verify_admission(Peer(PROOF), 'f' * 32)

    def test_nonzero_prefix(self):
        with self.assertRaisesRegex(RuntimeError, 'admission-mismatch'):
            verify_admission(Peer(b'X' + PROOF[1:]), OP)

    def test_truncated(self):
        with self.assertRaisesRegex(RuntimeError, 'admission-truncated'):
            verify_admission(Peer(PROOF[:-1]), OP)


if __name__ == '__main__':
    unittest.main()
