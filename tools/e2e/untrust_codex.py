"""Codex 설정(config.toml)에서 경로에 표시 글자가 든 [projects."..."] 항목만 뺀다. E2E 가 연 실습 폴더용.

    python untrust_codex.py <config.toml> <표시 글자>
"""
import re
import sys

path, mark = sys.argv[1], sys.argv[2]
raw = open(path, encoding="utf-8", newline="").read()
crlf = "\r\n" in raw
text = raw.replace("\r\n", "\n")
pattern = r"(?ms)^\[projects\.[^\]\n]*" + re.escape(mark) + r"[^\]\n]*\]\n(?:(?!^\[).*\n?)*"
new = re.sub(pattern, "", text)
if new != text:
    open(path, "w", encoding="utf-8", newline="").write(new.replace("\n", "\r\n") if crlf else new)
    print("Codex 신뢰 항목 정리:", len(re.findall(pattern, text)))
