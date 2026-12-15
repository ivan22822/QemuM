"""Run after test_transfer_boot.py. Only disposable plans are displayed."""
from build import ROOT,GUI,compile_program
import subprocess
import tempfile
from pathlib import Path

def main():
    exe=ROOT/'build/TransferVisualTests.exe'
    compile_program(exe,'TransferVisualTests',[ROOT/'tests/gui/TransferVisualTests.cs'],manifest=GUI/'app.manifest')
    with tempfile.TemporaryDirectory() as tmp:
        (Path(tmp)/'machines').mkdir()
        subprocess.run([str(exe),str(ROOT/'build/screens'),tmp,str(ROOT/'build/transfer-plans')],timeout=180,check=True)
if __name__=='__main__':
    main()
