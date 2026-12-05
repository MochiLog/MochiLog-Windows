# Dependency verification for 1.0.4 beta

Both desktop apps use the stable PyPI release [pymobiledevice3 11.69.1](https://pypi.org/project/pymobiledevice3/11.69.1/) and Nuitka 4.4.1. The collector remains self-contained. The download requires no system Python.

The upstream [11.59.0 to 11.69.1 comparison](https://github.com/doronz88/pymobiledevice3/compare/v11.59.0...v11.69.1) adds crash symbolication dependencies, adjusts reconnection waiting, and removes a redundant remote Lockdown initializer. MochiLog uses the crash list/pull, discovery and trust commands with their existing arguments. The direct provider compatibility check covers creation, error propagation and cleanup without a connected device.

Windows also uses Windows App SDK 2.7.0, Windows SDK Build Tools 10.0.28000.3231, WinApp Build Tools 0.8.0 and QRCoder 1.9.0. The Python transport, native encrypted protocol and support export tests run in the Windows release configuration.

[CI run 47478697527](https://github.com/MochiLog/MochiLog-Windows/actions/runs/47478697527) passed the transport, encrypted protocol, support export, self-contained Release build, and installation, uninstallation and reinstallation checks. The compiled collector passed in isolation before packaging and after installation. It verified the pinned version, seven compiled modules, the direct-provider contract, and discovery, trust and crash command argument shapes.

A separate self-contained WinUI Release publish succeeded on the physical Windows development machine at the exact source commit. That check left the installed application and pairings alone. No new physical phone collection or transfer is claimed.

[GitHub beta v1.0.4-beta.1](https://github.com/MochiLog/MochiLog-Windows/releases/tag/v1.0.4-beta.1) points to source commit 43f1b6a3c3cd5b35e59d2a631361d3d1a712d9cf. The public installer SHA-256 is 9319eb40af967c7380fdcfbf752a3302ac5c754233f8fb172a06fd95988978b9. The latest stable release remains v1.0.3. The existing updater's numeric version parser excludes the suffixed beta tag.
