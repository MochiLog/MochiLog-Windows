"""Packaged entry point for the maintained Apple-device library.

Native Swift/C# code launches this executable without requiring users to
install Python. The two local adapters add bounded direct-IP and battery API
calls; application state, log selection, retention and encryption stay native.
"""

from multiprocessing import freeze_support
import os
import sys
import traceback

freeze_support()


def _configure_utf8_streams() -> None:
    """日本語 Windows (CP932) 等での文字化け・絵文字出力失敗を防ぐため標準入出力を UTF-8 に統一する。"""
    for stream in (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if callable(reconfigure):
            try:
                reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass


if __name__ == "__main__":
    _configure_utf8_streams()
    code = 0
    try:
        if len(sys.argv) > 1 and sys.argv[1] == "--mochilog-build-info":
            from CollectorBuildInfo import main as build_info_main

            build_info_main()
        elif len(sys.argv) > 1 and sys.argv[1] == "battery-snapshot":
            from BatterySnapshot import main as snapshot_main

            snapshot_main(sys.argv[2:])
        elif len(sys.argv) > 1 and sys.argv[1] == "direct-rsd":
            from DirectRsd import main as direct_main

            direct_main(sys.argv[2:])
        else:
            from pymobiledevice3 import __main__ as pmd3_main

            # MochiLog が使用するサブコマンドのみ公開し、--help 等での未使用コマンド動的ロードを防ぐ
            allowed_groups = {"bonjour", "crash", "lockdown", "remote", "usbmux"}
            if hasattr(pmd3_main, "CLI_GROUPS") and isinstance(pmd3_main.CLI_GROUPS, dict):
                pmd3_main.CLI_GROUPS = {
                    key: value
                    for key, value in pmd3_main.CLI_GROUPS.items()
                    if key in allowed_groups
                }
            # pymobiledevice3 11.x は異常終了時に SystemExit ではなく IntEnum/int の終了コードを返す
            result = pmd3_main.main()
            if isinstance(result, int) and not isinstance(result, bool):
                code = int(result)
    except SystemExit as error:
        if error.code is None:
            code = 0
        elif isinstance(error.code, int) and not isinstance(error.code, bool):
            code = int(error.code)
        else:
            code = 1
    except BaseException:
        traceback.print_exc()
        code = 1
    # Native remotepairing can still call into ctypes on a GCD worker while
    # Python finalizes. Exit after flushing CLI output to avoid that race.
    sys.stdout.flush()
    sys.stderr.flush()
    os._exit(code)
