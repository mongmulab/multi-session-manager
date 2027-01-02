"""agy 에 E2E 가 남긴 것만 치운다: trustedWorkspaces 의 실습 폴더 항목과, 그 폴더에서 시작한 대화.

    python forget_agy.py <표시 글자(경로 일부)> <시작 시각(유닉스 초)>

대화는 시작 시각 뒤에 만든 것 가운데 작업 폴더에 표시 글자가 든 것만 agy 에 지워 달라고 한다.
"""
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.parse
from pathlib import Path

mark, since = sys.argv[1].replace("\\", "/").lower(), float(sys.argv[2])
home = Path.home() / ".gemini" / "antigravity-cli"

settings = home / "settings.json"
if settings.exists():
    with open(settings, encoding="utf-8", newline="") as f:
        text = f.read()
    data = json.loads(text)
    trusted = data.get("trustedWorkspaces") or []
    keep = [t for t in trusted if mark not in str(t).replace("\\", "/").lower()]
    if len(keep) != len(trusted):
        data["trustedWorkspaces"] = keep
        new = json.dumps(data, ensure_ascii=False, indent=2) + ("\n" if text.endswith("\n") else "")
        with open(settings, "w", encoding="utf-8", newline="") as f:
            f.write(new.replace("\n", "\r\n") if "\r\n" in text else new)
        print("agy 신뢰 항목 정리:", len(trusted) - len(keep))

agy = shutil.which("agy") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "agy", "bin", "agy.exe")
for db in (home / "conversations").glob("*.db"):
    if db.stat().st_ctime < since or not re.fullmatch(r"[0-9a-fA-F-]{36}", db.stem):
        continue
    # 작업 폴더는 file:///… URI 로 들어 있다. 아직 본 파일에 합치지 않은 기록(-wal)도 본다.
    raw = b"".join(p.read_bytes() for p in (db, Path(str(db) + "-wal")) if p.exists())
    uris = [urllib.parse.unquote(u.decode("utf-8", "ignore")).lower() for u in re.findall(rb"file:///[\x21-\x7e]+", raw)]
    if any(mark in u for u in uris):
        r = subprocess.run([agy, "conversations", "clean", "--yes", db.stem], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=60)
        print("agy 대화 지움" if r.returncode == 0 else "agy 대화를 지우지 못함", db.stem)
