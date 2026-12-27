"""Build the Windows widget locally. Never installs or uploads anything."""
import argparse
import hashlib
from pathlib import Path
import struct
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
SOLUTION = 'ClaudeUsageWidget.sln'


def dotnet(*args):
    subprocess.run(['dotnet', *args], cwd=ROOT, check=True)


def test():
    dotnet('restore', SOLUTION)
    dotnet('test', SOLUTION, '-c', 'Release', '-p:Platform=x64', '--no-restore')
    dotnet('format', SOLUTION, '--verify-no-changes', '--no-restore')


def build():
    dist = ROOT / 'dist'
    dist.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=dist) as folder:
        stage = Path(folder)
        assets = []
        for rid, machine in [('win-x64', 0x8664), ('win-arm64', 0xAA64)]:
            dotnet('publish', 'ClaudeUsageWidget', '-r', rid, '-c', 'Release',
                   '--self-contained', 'true', '-p:PublishSingleFile=true',
                   '-p:DebugType=None', '-p:DebugSymbols=false', '-p:ContinuousIntegrationBuild=true',
                   '-p:EnableCompressionInSingleFile=true', '-o', str(stage / rid))
            exe = stage / f'ClaudeUsageWidget-{rid}.exe'
            (stage / rid / 'ClaudeUsageWidget.exe').replace(exe)
            with exe.open('rb') as f:
                f.seek(60)
                f.seek(int.from_bytes(f.read(4), 'little'))
                if f.read(6) != struct.pack('<4sH', b'PE\0\0', machine):
                    raise ValueError(f'Unexpected architecture: {exe.name}')
                f.seek(0)
                digest = hashlib.file_digest(f, 'sha256').hexdigest()
            checksum = stage / (exe.name + '.sha256')
            checksum.write_text(f'{digest}  {exe.name}\n', encoding='ascii')
            assets.extend([exe, checksum])
        for asset in assets:
            asset.replace(dist / asset.name)
            print(dist / asset.name)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['test', 'build'])
    parser.add_argument('kind', nargs='?', choices=['wpf'], default='wpf')
    args = parser.parse_args()
    test()
    if args.action == 'build':
        build()
