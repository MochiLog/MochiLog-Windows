#!/usr/bin/env python3
"""Compile the maintained device library and adapters; include their runtime."""

import argparse
import importlib
import json
import os
from pathlib import Path
import pkgutil
import shutil
import subprocess
import sys
import time


# MochiLog が実際に使用する pymobiledevice3 CLI サブコマンド群
ALLOWED_PMD3_CLI_MODULES = {
    "cli_common",
    "bonjour",
    "crash",
    "lockdown",
    "remote",
    "usbmux",
}

# MochiLog の実行パスでトップレベル import されず一切使用しない巨大パッケージ群
UNUSED_TOP_LEVEL_MODULES = [
    # 対話シェル・補完・画像描画系（pymobiledevice3.utils.start_ipython_shell 内の遅延 import のみ）
    "IPython",
    "jedi",
    "parso",
    "PIL",
    "matplotlib_inline",
    "traitlets",
    "stack_data",
    "executing",
    "asttokens",
    "pure_eval",
    # WebDAV サーバ系（cli_common.run_afc_webdav_cli 内の遅延 import のみ）
    "asgi_webdav",
    "dataclass_wizard",
    "aiofiles",
    "pymobiledevice3.services.webdav",
    "pymobiledevice3.services.webdav_mount",
    # MochiLog が使用しない pymobiledevice3 サブシステムおよび関連巨大依存
    "pykdebugparser",
    "pcapng",
    "pyiosbackup",
    "av",
    "symbolicator_server",
    "pymobiledevice3.services.dvt",
    "pymobiledevice3.services.web_protocol",
    "pymobiledevice3.remote.core_device",
]


def collect_pruned_submodules(package_name: str, keep: set[str]) -> list[str]:
    """指定パッケージ配下のサブモジュールのうち、keep に含まれない未使用モジュールを列挙する。"""
    try:
        pkg = importlib.import_module(package_name)
    except Exception:
        return []
    pkg_path = getattr(pkg, "__path__", None)
    if not pkg_path:
        return []
    excluded = []
    for info in sorted(pkgutil.iter_modules(pkg_path), key=lambda item: item.name):
        if info.name not in keep:
            excluded.append(f"{package_name}.{info.name}")
    return excluded


def build_nuitka_pruning_flags() -> tuple[list[str], int]:
    """未使用の巨大モジュール群を除外するための Nuitka フラグ一覧を構築する。"""
    excluded: list[str] = list(UNUSED_TOP_LEVEL_MODULES)
    excluded += collect_pruned_submodules("pymobiledevice3.cli", ALLOWED_PMD3_CLI_MODULES)
    excluded += collect_pruned_submodules("pygments.lexers", {"_mapping", "data", "hexdump"})
    excluded += collect_pruned_submodules(
        "pygments.formatters", {"_mapping", "terminal", "terminal256"}
    )
    excluded += collect_pruned_submodules(
        "pygments.styles", {"_mapping", "default", "native", "stata_dark"}
    )
    # 重複を除去しつつ決定論的な順序を維持する
    unique_excluded = list(dict.fromkeys(excluded))
    flags = [f"--nofollow-import-to={name}" for name in unique_excluded]
    return flags, len(unique_excluded)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--jobs", type=int, default=1)
    args = parser.parse_args()
    if args.jobs < 1 or sys.version_info < (3, 13):
        raise SystemExit("Python 3.13+ and at least one compiler job are required.")
    root = Path(__file__).resolve().parents[1]
    output = root / "Build" / "Nuitka"
    output.mkdir(parents=True, exist_ok=True)
    executable = "pymobiledevice3.exe" if sys.platform == "win32" else "mochilog-collector"

    # MochiLog が使用するモジュールを明示同梱し、pymobiledevice3 全パッケージ強制コンパイルを回避する
    platform_osu_module = (
        "pymobiledevice3.osu.win_util"
        if sys.platform == "win32"
        else "pymobiledevice3.osu.posix_util"
    )
    required_modules = [
        "DirectRsd",
        "BatterySnapshot",
        "CollectorBuildInfo",
        "pymobiledevice3.__main__",
        "pymobiledevice3.cli.bonjour",
        "pymobiledevice3.cli.crash",
        "pymobiledevice3.cli.lockdown",
        "pymobiledevice3.cli.remote",
        "pymobiledevice3.cli.usbmux",
        "pymobiledevice3.services.diagnostics",
        "pymobiledevice3.services.crash_reports",
        "pymobiledevice3.remote.tunnel_service",
        "pymobiledevice3.remote.userspace_tunnel",
        "pymobiledevice3.remote.native_tunnel",
        platform_osu_module,
        "pygments.lexers.data",
        "pygments.lexers.hexdump",
        "pygments.formatters.terminal256",
        "pygments.styles.native",
        "pygments.styles.stata_dark",
    ]
    pruning_flags, pruned_count = build_nuitka_pruning_flags()

    command = [
        sys.executable,
        "-m",
        "nuitka",
        "--mode=standalone",
        "--output-dir=" + str(output),
        "--output-filename=" + executable,
        "--jobs=" + str(args.jobs),
        "--assume-yes-for-downloads",
        "--show-scons",
        "--python-flag=isolated",
        "--python-flag=safe_path",
        "--python-flag=unbuffered",
        "--include-package-data=pymobiledevice3",
        "--include-package=pytun_pmd3",
        "--include-package-data=pytun_pmd3",
        *[f"--include-module={module}" for module in required_modules],
        *pruning_flags,
        "--user-package-configuration-file="
        + str(root / "scripts/collector.nuitka-package.config.yml"),
        "--report=" + str(output / "compilation-report.xml"),
    ]
    low_memory = os.environ.get("MOCHILOG_COMPILER_LOW_MEMORY", "1") != "0"
    cold_build = os.environ.get("MOCHILOG_COLLECTOR_COLD_BUILD", "0") == "1"
    if low_memory:
        command.append("--low-memory")
    if cold_build:
        command.append("--disable-cache=all")
    # The CLI queries its own version dynamically. Nuitka handles dependency
    # metadata at the import sites; build-only distributions must not be bundled.
    command.append("--include-distribution-metadata=pymobiledevice3")
    if sys.platform == "win32":
        command += ["--msvc=latest", "--windows-console-mode=force"]
    command.append(str(root / "CollectorEntry.py"))
    started = time.monotonic()
    print(
        json.dumps(
            {
                "phase": "native-compile",
                "jobs": args.jobs,
                "lowMemory": low_memory,
                "coldBuild": cold_build,
                "prunedModules": pruned_count,
            }
        ),
        flush=True,
    )
    subprocess.run(command, cwd=root, check=True)
    compiled_at = time.monotonic()
    distribution = output / "CollectorEntry.dist"
    if not (distribution / executable).is_file():
        raise SystemExit("Compiled standalone collector was not produced.")
    # Replace the entire native helper folder to avoid
    # accidentally retaining files from an older compiler/dependency version.
    destination = root / "Build" / "Collector"
    if destination.exists():
        shutil.rmtree(destination)
    shutil.copytree(distribution, destination)
    subprocess.run(
        [
            sys.executable,
            str(root / "scripts/test-compiled-collector.py"),
            str(destination / executable),
        ],
        cwd=root,
        check=True,
    )
    metrics = {
        "schema": 1,
        "jobs": args.jobs,
        "lowMemory": low_memory,
        "coldBuild": cold_build,
        "prunedModules": pruned_count,
        "compileSeconds": round(compiled_at - started, 3),
        "stageAndVerifySeconds": round(time.monotonic() - compiled_at, 3),
    }
    (root / "Build/collector-build-metrics.json").write_text(
        json.dumps(metrics, indent=2) + "\n", encoding="utf-8"
    )
    print(json.dumps(metrics), flush=True)


if __name__ == "__main__":
    main()
