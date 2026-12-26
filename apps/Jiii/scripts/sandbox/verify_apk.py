"""Read-only packaged-runtime check; no device access or installation.

Usage: python scripts/sandbox/verify_apk.py path/to/candidate.apk [--track debian|alpine]
       python scripts/sandbox/verify_apk.py path/to/candidate.aab [--track debian|alpine]
Checks the actual ZIP entries, not just pre-build asset files (AAPT rewrites .gz).
Android App Bundles carry the same payload under the mandatory base/ module prefix.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import zipfile


def check_arm64(name, data):
    if data[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', data, 18)[0] != 183:
        raise ValueError(f'Expected AArch64 ELF64: {name}')
    start, = struct.unpack_from('<Q', data, 32)
    step, count = struct.unpack_from('<HH', data, 54)
    headers = [struct.unpack_from('<IIQQQQQQ', data, start + i * step) for i in range(count)]
    loads = [h for h in headers if h[0] == 1]
    if not loads or any(h[-1] < 16384 or (h[2] - h[3]) % 16384 for h in loads):
        raise ValueError(f'ELF not 16 KiB aligned: {name}')


def verify(package: Path, track=None, native_git=None, tailscale_dir=None) -> dict:
    bundle = package.suffix.lower() == '.aab'
    root = 'base/' if bundle else ''
    with zipfile.ZipFile(package) as archive:
        names = archive.namelist()
        if bundle and not any(n.startswith(root) for n in names):
            raise ValueError('App Bundle is missing its base/ module')
        manifest = json.loads(archive.read(root + 'assets/sandbox/runtime.json'))
        schema = manifest['schemaVersion']
        if schema not in (1, 2) or manifest['abi'] != 'arm64-v8a':
            raise ValueError('Unsupported runtime schema/ABI')
        if track is not None and schema != {'alpine': 1, 'debian': 2}[track]:
            raise ValueError(f'Runtime does not match requested track: {track}')
        checked = []
        if schema == 2:
            pinned = Path(__file__).resolve().parents[2] / 'shared/sandbox/debian/runtime.json'
            if manifest != json.loads(pinned.read_bytes()):
                raise ValueError('Debian runtime lock mismatch')
            allowed = {root + 'assets/sandbox/runtime.json', root + 'assets/sandbox/launcher.sha256'}
            git = root + 'lib/arm64-v8a/libjiii_git_exec.so'
            git_hash = root + 'assets/sandbox/native-git.sha256'
            if native_git is not None or git in names or git_hash in names:
                allowed.add(git_hash)
                native = archive.read(git)
                check_arm64(git, native)
                if archive.read(git_hash).decode('ascii').strip().lower() != hashlib.sha256(native).hexdigest():
                    raise ValueError('Native Git SHA-256 mismatch')
                if native_git is not None and native != native_git.read_bytes():
                    raise ValueError('Native Git differs from the specified build')
                for license_name in ('LICENSE.git', 'NOTICE.git'):
                    if not archive.read(root + 'assets/' + license_name).strip():
                        raise ValueError(f'Empty Git notice: {license_name}')
                checked.append(git)
            helper = 'libjiii_tailscale_exec.so'
            tailscale = root + 'lib/arm64-v8a/' + helper
            if tailscale_dir is not None or tailscale in names:
                native = archive.read(tailscale)
                check_arm64(tailscale, native)
                if tailscale_dir is not None and native != (tailscale_dir / helper).read_bytes():
                    raise ValueError('Tailscale helper differs from the specified build')
                if not archive.read(root + 'assets/LICENSE.tailscale').strip():
                    raise ValueError('Empty Tailscale license')
                checked.append(tailscale)
            files = [n for n in names if n.startswith(root + 'assets/sandbox/') and not n.endswith('/')]
            if len(files) != len(allowed) or set(files) != allowed or any('alpine-python' in n or n.endswith('/libproot-loader32.so') for n in names):
                raise ValueError('Unexpected runtime payload in .NET package')
            checked.extend(sorted(allowed))
        for item in (manifest['archives'] if schema == 1 else ()):
            name = root + 'assets/' + item['asset']
            digest = hashlib.sha256(archive.read(name)).hexdigest()
            if digest != item['sha256']:
                raise ValueError(f'Packaged archive hash mismatch: {name}')
            checked.append(name)
        for item in manifest['binaries']:
            name = root + 'lib/arm64-v8a/' + item['name']
            data = archive.read(name)
            if schema == 2:
                check_arm64(name, data)
            digest = hashlib.sha256(data).hexdigest()
            if digest != item['sha256']:
                raise ValueError(f'Packaged binary hash mismatch: {name}')
            checked.append(name)
        launcher_name = root + 'lib/arm64-v8a/libjiii_sandbox_exec.so'
        launcher = archive.read(launcher_name)
        if launcher[:5] != b'\x7fELF\x02':
            raise ValueError('Missing ELF64 launcher')
        if schema == 2:
            check_arm64('launcher', launcher)
            if archive.read(root + 'assets/sandbox/launcher.sha256').decode('ascii').strip().lower() != hashlib.sha256(launcher).hexdigest():
                raise ValueError('Launcher SHA-256 mismatch')
            checked.append(launcher_name)
        with package.open('rb') as source:
            package_hash = hashlib.file_digest(source, 'sha256').hexdigest()
        return {'apk': str(package.resolve()), 'format': 'aab' if bundle else 'apk',
                'runtimeVersion': manifest['version'],
                'verifiedEntries': checked, 'launcher': 'ELF64',
                'apkSha256': package_hash}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('apk', type=Path, help='candidate .apk or .aab package')
    parser.add_argument('--track', choices=('debian', 'alpine'), help='Require a specific release track')
    parser.add_argument('--native-git', type=Path)
    parser.add_argument('--tailscale-dir', type=Path)
    args = parser.parse_args()
    print(json.dumps(verify(args.apk, args.track, args.native_git, args.tailscale_dir), indent=2))
