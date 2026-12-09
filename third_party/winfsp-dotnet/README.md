# WinFsp .NET binding

Copy of `src/dotnet` from [WinFsp](https://github.com/winfsp/winfsp) (commit `ada6de1`, WinFsp 2.2).

One change (marked `LanDrive:` — taken from the LanDrive project in `Interop.cs`): the version check uses a constant API version (2.0) instead of the
file at `Assembly.Location`, which is empty in a single-file exe (the assembly version is not used: release builds
override it with the app version). The project sets `Product` to `WinFsp` and the
version to 2.0.0, because the binding derives the driver DLL name and the required version from them.

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.
GPLv3 with the FLOSS exception, see `License.txt`.

The binding is compiled into `ExtDrive.WinFsp.dll`; the driver itself (`winfsp-x64.dll`, the kernel driver and
the network provider) comes from the WinFsp installer, which the ExtDrive setup installs.
