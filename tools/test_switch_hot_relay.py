"""Run focused tests of the native hot network relay and its control actions."""
import argparse
import subprocess
import tempfile

from build import HIDDEN, ROOT, compiler


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--fixture',action='store_true',help='use a test peer matcher when native TCP owner inspection is unavailable')
    parser.add_argument('--busy-port',action='store_true',help='isolate the busy switch port regression (requires --fixture)')
    args=parser.parse_args()
    if args.busy_port and not args.fixture:
        parser.error('--busy-port requires --fixture')
    output=ROOT/'build/switch-hot-network'
    output.mkdir(parents=True,exist_ok=True)
    exe=output/'HotRelayTests.exe'
    sources=sorted((ROOT/'src/switch').glob('*.cs'))
    subprocess.run([compiler(),'/nologo','/platform:x64','/main:HotRelayTests','/out:'+str(exe),
                    '/reference:System.Web.Extensions.dll',*map(str,sources),
                    str(ROOT/'tests/switch/HotRelayTests.cs')],check=True)
    with tempfile.TemporaryDirectory(dir=output) as temp:
        result=subprocess.run([str(exe),temp]+(['--fixture'] if args.fixture else [])+(['--busy-port'] if args.busy_port else []),
                              capture_output=True,text=True,errors='replace',timeout=20,creationflags=HIDDEN)
        print((result.stdout+result.stderr).strip())
        result.check_returncode()


if __name__=='__main__':
    main()
