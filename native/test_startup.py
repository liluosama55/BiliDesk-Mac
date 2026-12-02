#!/usr/bin/env python3
"""Slow-network first-frame regression; no external service or logged-in account.
Usage: python3 native/test_startup.py [PLAYER_BINARY]
Each stream is Range-served at a fixed rate. Success must precede a complete video transfer.
Synthetic H.264/AAC verifies decoded video, tracks and clock, not physical speaker output.
"""
import argparse
import http.server
import json
import os
import signal
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import time

root = Path(__file__).resolve().parent
parser = argparse.ArgumentParser()
parser.add_argument('player',nargs='?',default=str(root/'build/BiliDeskPlayer'))
parser.add_argument('--bridge',help='Production adapter test-host DLL')
parser.add_argument('--baseline',action='store_true',help='Measure older full-preload binaries without fast-start assertions')
parser.add_argument('--unindexed',action='store_true',help='Also exercise fragmented MP4 without global sidx')
args = parser.parse_args()
player = Path(args.player).resolve()
with tempfile.TemporaryDirectory(prefix='bilidesk-startup-') as tmp:
    work = Path(tmp)
    for name, encoding in {
        'video': ['-f','lavfi','-i','testsrc2=size=640x360:rate=30','-t','60','-an','-c:v','libx264','-preset','ultrafast','-b:v','1600k','-g','30'],
        'audio': ['-f','lavfi','-i','sine=frequency=440:sample_rate=48000','-t','60','-vn','-c:a','aac','-b:a','96k'],
    }.items():
        subprocess.run(['ffmpeg','-hide_banner','-loglevel','error','-y',*encoding,'-movflags','frag_keyframe+empty_moov+default_base_moof'+('' if args.unindexed else '+global_sidx'),str(work / (name+'.mp4'))],check=True,timeout=90)
    data = {name:(work/(name+'.mp4')).read_bytes() for name in ('video','audio')}
    sent = {'video':0,'audio':0}
    requests = []
    gate = threading.Lock()
    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            name = self.path.strip('/').split('.')[0]
            if name not in data: self.send_error(404); return
            if self.headers.get('Referer') != 'https://www.bilibili.com/' or self.headers.get('User-Agent') != 'BiliDesk-Startup/1': self.send_error(403); return
            blob = data[name]; start = 0; end = len(blob)-1
            value = self.headers.get('Range')
            if value:
                import re
                match = re.fullmatch(r'bytes=(\d+)-(\d*)',value)
                if not match: self.send_error(416); return
                start = int(match[1]); end = min(int(match[2]) if match[2] else end,end)
                if start > end: self.send_error(416); return
            with gate: requests.append({'stream':name,'range':value})
            self.send_response(206 if value else 200)
            self.send_header('Content-Type','video/mp4' if name == 'video' else 'audio/mp4')
            self.send_header('Accept-Ranges','bytes'); self.send_header('Content-Length',str(end-start+1))
            if value: self.send_header('Content-Range',f'bytes {start}-{end}/{len(blob)}')
            self.end_headers()
            chunk = 32768 if name == 'video' else 4096
            try:
                for pos in range(start,end+1,chunk):
                    part = blob[pos:min(pos+chunk,end+1)]
                    self.wfile.write(part); self.wfile.flush()
                    with gate: sent[name] += len(part)
                    time.sleep(.125)
            except (BrokenPipeError,ConnectionResetError): pass
        def log_message(self,*args): pass
    server = http.server.ThreadingHTTPServer(('127.0.0.1',0),Handler)
    server.daemon_threads = True
    threading.Thread(target=server.serve_forever,daemon=True).start()
    descriptor = {'title':'Slow network progressive startup','videoUrl':f'http://127.0.0.1:{server.server_port}/video.mp4','audioUrl':f'http://127.0.0.1:{server.server_port}/audio.mp4','referer':'https://www.bilibili.com/','userAgent':'BiliDesk-Startup/1','durationSeconds':60}
    request = work/'request.json'; request.write_text(json.dumps(descriptor))
    started = time.monotonic()
    try:
        command = [str(root.parent/'tooling/dotnet/dotnet'),args.bridge,'--self-test',str(request),str(player)] if args.bridge else [str(player),'--self-test',str(request)]
        proc = subprocess.Popen(command,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,start_new_session=True)
        try:
            stdout,stderr = proc.communicate(timeout=80 if args.baseline else 25)
        except subprocess.TimeoutExpired:
            os.killpg(proc.pid,signal.SIGKILL); stdout,stderr = proc.communicate()
            print(json.dumps({'timeout':True,'stdout':stdout,'stderr':stderr,'requests':requests},indent=2),flush=True)
            raise
        elapsed = time.monotonic()-started
        result = json.loads(stdout)
        report = {'elapsedSeconds':round(elapsed,3),'bytesSent':dict(sent),'totalBytes':{k:len(v) for k,v in data.items()},'player':result,'requests':requests,'stderr':stderr}
        print(json.dumps(report,indent=2))
        assert proc.returncode == 0 and result['ok'] and result['decodedVideoFrame'] and result['audioTracks'] > 0 and result['progressSeconds'] >= .75,report
        if not args.baseline:
            assert not result['preloadFallback'], 'Unexpected full-preload fallback'
            assert result['firstFrameSeconds'] < 12, 'First decoded frame exceeded 12s'
            assert elapsed < 15, 'Cold first-frame plus 0.75s playback exceeded 15s'
            assert sent['video'] < len(data['video'])*.75, 'Video was substantially preloaded before playback'
        print('PASS baseline-playback-measured' if args.baseline else 'PASS slow-network-first-frame-before-full-download')
    finally:
        server.shutdown(); server.server_close()
