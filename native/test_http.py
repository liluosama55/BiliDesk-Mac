#!/usr/bin/env python3
"""Integration test: supplied H264/AAC MP4, localhost Range server, required headers.
Usage: python3 native/test_http.py native/build/self-test.mp4
ffmpeg is used only to prepare split test inputs, never by the shipped helper.
"""
import http.server
import json
from pathlib import Path
import re
import subprocess
import sys
import threading

root = Path(__file__).resolve().parent
media = Path(sys.argv[1]).resolve()
build = root / 'build'
for kind, option in [('video', '-an'), ('audio', '-vn')]:
    subprocess.run(['ffmpeg', '-hide_banner', '-loglevel', 'error', '-y', '-i', str(media), option,
                    '-c', 'copy', '-movflags', 'frag_keyframe+empty_moov+default_base_moof',
                    str(build / (kind + '.mp4'))], check=True)
requests = []
class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        requests.append({'path': self.path, 'range': self.headers.get('Range'),
                         'referer': self.headers.get('Referer'), 'userAgent': self.headers.get('User-Agent')})
        if self.headers.get('Referer') != 'https://www.bilibili.com/' or self.headers.get('User-Agent') != 'BiliDesk-Test/1':
            self.send_error(403)
            return
        if self.path.startswith('/fallback-') and self.headers.get('Range'):
            self.send_error(403)
            return
        files = {'/muxed.mp4': media, '/video.mp4': build / 'video.mp4', '/audio.mp4': build / 'audio.mp4', '/fallback-video.mp4': build / 'video.mp4', '/fallback-audio.mp4': build / 'audio.mp4'}
        if self.path not in files:
            self.send_error(404)
            return
        data = files[self.path].read_bytes()
        start, end = 0, len(data) - 1
        value = self.headers.get('Range')
        if value:
            match = re.fullmatch(r'bytes=(\d+)-(\d*)', value)
            if not match:
                self.send_error(416)
                return
            start = int(match[1])
            end = min(int(match[2]) if match[2] else end, end)
        self.send_response(206 if value else 200)
        self.send_header('Content-Type', 'video/mp4')
        self.send_header('Accept-Ranges', 'bytes')
        self.send_header('Content-Length', str(end - start + 1))
        if value:
            self.send_header('Content-Range', f'bytes {start}-{end}/{len(data)}')
        self.end_headers()
        try:
            self.wfile.write(data[start:end + 1])
        except (BrokenPipeError, ConnectionResetError):
            pass
    def log_message(self, *args):
        pass
server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
threading.Thread(target=server.serve_forever, daemon=True).start()
base = f'http://127.0.0.1:{server.server_port}'
results = {}
try:
    for kind in ['muxed', 'split', 'fallback']:
        descriptor = {'title': kind, 'videoUrl': base + ('/muxed.mp4' if kind == 'muxed' else '/video.mp4'),
                      'referer': 'https://www.bilibili.com/', 'userAgent': 'BiliDesk-Test/1'}
        if kind in ['split','fallback']:
            descriptor['audioUrl'] = base + ('/fallback-audio.mp4' if kind == 'fallback' else '/audio.mp4')
        if kind == 'fallback': descriptor['videoUrl'] = base + '/fallback-video.mp4'
        path = build / (kind + '-test.json')
        path.write_text(json.dumps(descriptor))
        command = [str(root.parent/'tooling/dotnet/dotnet'),sys.argv[2],'--self-test',str(path),str(build/'BiliDeskPlayer')] if kind == 'fallback' and len(sys.argv)>2 else [str(build/'BiliDeskPlayer'),'--self-test',str(path)]
        proc = subprocess.run(command, capture_output=True, text=True, timeout=70)
        results[kind] = {'exitCode': proc.returncode, 'stdout': proc.stdout, 'stderr': proc.stderr}
        decoded = json.loads(proc.stdout)
        assert proc.returncode == 0 and decoded['decodedVideoFrame'] and decoded['audioTracks'] > 0,results[kind]
        assert decoded['preloadFallback'] == (kind == 'fallback'),results[kind]
    results['requests'] = requests
    (build / 'http-test-results.json').write_text(json.dumps(results, indent=2))
    print(json.dumps(results, indent=2))
finally:
    server.shutdown()
sys.exit(0 if all(results[k]['exitCode'] == 0 for k in ['muxed', 'split', 'fallback']) else 1)
