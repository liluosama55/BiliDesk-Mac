#!/usr/bin/env python3
"""Scoped BiliDesk 0.2.1 cleanup. Dry run by default; never touches account/settings or source."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import signal
import subprocess
import tempfile
import time
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
VERSION = '0.2.1'
DIST = ROOT / 'dist'
DATA = Path.home() / 'Library/Application Support/BiliDeskMac'
parser = argparse.ArgumentParser()
parser.add_argument('--apply', action='store_true')
parser.add_argument('--stop-old', action='store_true')
args = parser.parse_args()
OLD_PREFIXES = [DIST / 'osx-arm64', DIST / '0.1.1', DIST / '0.2.0']

def processes():
    rows = []
    for line in subprocess.check_output(['ps', '-axo', 'pid=,command='], text=True).splitlines():
        fields = line.strip().split(maxsplit=1)
        if len(fields) == 2:
            rows.append((int(fields[0]), fields[1]))
    return rows

def old_processes():
    return [(pid, cmd) for pid, cmd in processes() if any(cmd.startswith(str(p) + '/') for p in OLD_PREFIXES)
            and ('/BiliDeskMac' in cmd or '/BiliDeskPlayer' in cmd)]

def size(path):
    if path.is_symlink(): return 0
    if path.is_file(): return path.stat().st_size
    if path.is_dir(): return sum(p.stat().st_size for p in path.rglob('*') if p.is_file() and not p.is_symlink())
    return 0

def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest() if path.is_file() else None

protected = {name: digest(DATA / name) for name in ['session.json', 'settings.json']}
report = {'version': VERSION, 'applied': args.apply, 'removed': [], 'removed_logical_bytes': 0,
          'stopped_old_pids': [], 'preserved': ['src', 'native source/tests', 'upstream', 'tooling SDK', 'current app/DMG/source zip', 'account session/settings', 'verification logs']}
if args.apply:
    app = DIST / VERSION / 'osx-arm64/BiliDesk Mac.app'
    assert plistlib.loads((app / 'Contents/Info.plist').read_bytes())['CFBundleShortVersionString'] == VERSION
    subprocess.run(['codesign', '--verify', '--deep', '--strict', str(app)], check=True)
    assert (DIST / f'BiliDesk-Mac-{VERSION}-arm64.dmg').is_file()
    with ZipFile(DIST / f'BiliDesk-Mac-{VERSION}-source.zip') as archive:
        assert archive.testzip() is None
    if args.stop_old:
        for pid, _ in old_processes():
            try: os.kill(pid, signal.SIGTERM); report['stopped_old_pids'].append(pid)
            except ProcessLookupError: pass
        deadline = time.monotonic() + 8
        while old_processes() and time.monotonic() < deadline:
            time.sleep(0.15)
    if old_processes():
        raise SystemExit('Old BiliDesk processes are still active; no files removed. Quit them first or use --stop-old.')

paths = list(OLD_PREFIXES)
for version in ['0.1.0', '0.1.1', '0.2.0']:
    paths += [DIST / f'BiliDesk-Mac-{version}-arm64.dmg', DIST / f'BiliDesk-Mac-{version}-source.zip']
paths += [DIST / name for name in ['SHA256SUMS.txt', 'SHA256SUMS-0.1.1.txt', 'SHA256SUMS-0.2.0.txt', '.DS_Store']]
for project in ['src/BiliDesk.Core', 'src/BiliDesk.Mac', 'tests/BiliDesk.Smoke', 'tests/BiliDesk.Navigation']:
    paths += [ROOT / project / 'bin', ROOT / project / 'obj']
paths += [ROOT / 'artifacts' / name for name in [
    'publish', 'AppIcon.iconset', 'bundle-test-data', 'finder-test-data', 'fix-gui-data', 'gui-0.2.0-test', 'gui-test-data', 'gui-0.2.1-test',
    'affected-audio.m4a', 'affected-hvc1.mp4', 'fixed-affected-audio.mp4', 'fixed-affected-video.mp4',
    'live-playback.json', 'affected-avc-playback.json', 'affected-local-split.json', 'affected-hvc1-split.json', 'fixed-affected-local.json',
    'player-select-sample.txt', 'player-select-sample2.txt']]
commands = [cmd for _, cmd in processes()]
playback = DATA / 'Playback'
if playback.is_dir():
    paths += [p for p in playback.iterdir() if re.fullmatch(r'[a-fA-F0-9]{32}\.json', p.name)
              and not any(str(p) in cmd for cmd in commands)]
# Only known player cache directories, and only when no player of any version is running.
if not any('/BiliDeskPlayer ' in cmd and cmd.startswith(str(DIST) + '/') for cmd in commands):
    paths += [p for p in Path(tempfile.gettempdir()).iterdir() if p.is_dir() and re.fullmatch(r'BiliDeskPlayer-[A-Fa-f0-9-]{36}', p.name)]

for path in paths:
    if not path.exists() and not path.is_symlink(): continue
    if not (path.is_relative_to(ROOT) or path.parent == playback or path.parent == Path(tempfile.gettempdir())):
        raise RuntimeError('Path outside cleanup scope')
    amount = size(path)
    label = str(path.relative_to(ROOT)) if path.is_relative_to(ROOT) else str(path).replace(str(Path.home()), '~')
    report['removed'].append({'path': label, 'logical_bytes': amount})
    report['removed_logical_bytes'] += amount
    if args.apply:
        if path.is_symlink() or path.is_file(): path.unlink()
        else: shutil.rmtree(path)
report['account_and_settings_unchanged'] = all(digest(DATA / name) == value for name, value in protected.items())
assert report['account_and_settings_unchanged']
output = ROOT / 'artifacts' / ('cleanup-0.2.1.json' if args.apply else 'cleanup-0.2.1-preview.json')
output.parent.mkdir(parents=True, exist_ok=True)
output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
print(json.dumps({'applied': args.apply, 'entries': len(report['removed']), 'logical_MiB': round(report['removed_logical_bytes'] / 1048576, 1),
                  'stopped_old_processes': len(report['stopped_old_pids']), 'account_and_settings_unchanged': report['account_and_settings_unchanged']}, ensure_ascii=False))
