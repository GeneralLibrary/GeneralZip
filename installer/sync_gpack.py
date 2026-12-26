#!/usr/bin/env python
"""installer/GeneralZip.gpack 同步脚本：由 make-installer.ps1 调用。

用法: python -I sync_gpack.py <version> <publishDir>
把版本号与发布路径/图标/输出目录同步进 .gpack（保留 advanced NSIS 片段不动）。
"""
import io
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
GPACK = os.path.join(HERE, "GeneralZip.gpack")


def main() -> int:
    if len(sys.argv) < 3:
        print("usage: sync_gpack.py <version> <publishDir>")
        return 2
    version, publish_dir = sys.argv[1], sys.argv[2]
    icon = os.path.join(REPO, "docs", "GeneralZip.ico")
    output_dir = os.path.join(HERE, "output")

    with io.open(GPACK, "r", encoding="utf-8") as f:
        g = json.load(f)

    g["version"] = version
    g["sources"][0]["path"] = publish_dir
    g["install"]["dir"] = "$PROGRAMFILES64\\{name}"
    g["shortcuts"]["icon"] = icon
    g["build"]["outputDir"] = output_dir
    g["build"]["icon"] = icon

    with io.open(GPACK, "w", encoding="utf-8") as f:
        json.dump(g, f, ensure_ascii=False, indent=2)
        f.write("\n")
    print(f"gpack synced: version={version}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
