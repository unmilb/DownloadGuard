# Download Guard

*By Unmil*

A tiny Windows tray app that **keeps your PC awake while something is downloading**, then lets it sleep normally once the network goes quiet.

There's no installer, no admin rights and no background service. It's a single 26 KB `.exe`.

![Download Guard's tray menu, opened from its icon near the Windows clock](docs/screenshot.png)

**[⬇ Download the latest release](https://github.com/unmilb/DownloadGuard/releases/latest)**

## How it works

Every 5 seconds Download Guard reads how many bytes your real network adapters have received. Virtual, VPN, Hyper-V and Bluetooth adapters are skipped so traffic isn't counted twice. It averages the speed over 30 seconds. While that average stays above the threshold (200 KB/s by default), it asks Windows not to sleep through [`SetThreadExecutionState`](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-setthreadexecutionstate). Once the speed stays below the threshold for 3 minutes, it gives control back to Windows.

It works with any downloader (browsers, Steam, game launchers, torrent clients, Windows Update) because it watches the network, not a particular app.

## Tray icon

| Colour | Meaning |
| ------ | ------- |
| Grey   | Watching, no download |
| Green  | Download detected, PC kept awake |
| Blue   | Manual keep-awake (timer or "until I turn it off") |
| Orange | Paused, normal sleep |

Right-click the icon for these options:

- **Auto:** stay awake while downloading (default)
- **Keep awake for 1 / 2 / 4 hours**, or **until I turn it off**
- **Pause:** normal sleep
- **Counts as downloading above...:** 100 KB/s, 200 KB/s, 500 KB/s or 1 MB/s
- **Keep screen on too:** also stops the display from turning off
- **Start with Windows:** adds itself to `HKCU\...\Run` (current user only)

Double-click the icon to see the current status. Only one copy can run at a time.

Settings are saved in `DownloadGuard.json` next to the exe.

> **Note:** closing the laptop lid still sleeps the PC. To download with the lid closed, go to
> *Control Panel → Power Options → Choose what closing the lid does* and set *Plugged in* to **Do nothing**.

## Build

You don't need Visual Studio. The C# compiler that comes with .NET Framework 4.x (built into Windows 10/11) is enough:

```bat
build.bat
```

This produces `DownloadGuard.exe`, using `app.ico` as its icon if that file is present.

## License

[MIT](LICENSE) © 2026 Unmil
