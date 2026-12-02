#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""读取 `感官.exe 读 5` 生成的 CSV，做最小检查/打印。
不依赖第三方库。
"""
import csv
import sys

# Windows 控制台 UTF-8，避免中文列名乱码
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

KEYS = ("亮", "lum", "梯度", "grad", "运动", "motion", "rms", "响度", "loud", "峰", "peak", "流", "flow")


def main(path: str) -> int:
    # utf-8-sig 去掉 PowerShell Out-File 的 BOM
    with open(path, "r", encoding="utf-8-sig", errors="replace", newline="") as f:
        rows = list(csv.reader(f))
    if not rows:
        print("空文件", file=sys.stderr)
        return 2
    # 感官 CSV 第一行通常是 # 注释，第二行表头
    header = None
    data = []
    for i, row in enumerate(rows):
        if not row:
            continue
        if row[0].lstrip().startswith("#"):
            continue
        if header is None:
            header = row
            continue
        data.append(row)
    if header is None:
        print("找不到表头", file=sys.stderr)
        return 2
    print(f"列数={len(header)} 数据行={len(data)}")
    picked = [(i, h) for i, h in enumerate(header) if any(k.lower() in h.lower() for k in KEYS)]
    print(f"命中关键列={len(picked)}")
    for i, h in picked[:20]:
        vals = [r[i] for r in data[:5] if i < len(r)]
        print(f"  [{i}] {h} = {vals}")
    print("\n前 3 行前 8 列：")
    for r in data[:3]:
        print("  ", r[:8])
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print("用法: python read_last5.py last5.csv", file=sys.stderr)
        raise SystemExit(2)
    raise SystemExit(main(sys.argv[1]))
