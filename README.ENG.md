<a name="-english-introduction"></a>

## English Introduction

**O-Lock** is a smart auto-lock tool tailored for **OPPO / OnePlus** users using "PC Connect".

### 🧐 Why this tool?

When using **OPPO Connect (PC Connect)**, the native Windows "Dynamic Lock" often fails because the connection occupies the Bluetooth channel, making the signal unstable.

**O-Lock** solves this by monitoring the **TCP connections** of the OPPO Connect main process (`O+Connect.exe`) directly, instead of relying on Bluetooth RSSI. **If file transfer works, O-Lock knows you are there!**

### 🧠 How it Works

1.  **⚪ Gray (Waiting)**: Waits for `O+Connect.exe` to start. No lock action.
2.  **🟡 Yellow (Buffering)**: App started. Waits 60s for the phone to connect.
    - Connected -> **Green**.
    - Timeout -> **Locks Screen**.
3.  **🟢 Green (Guarding)**: Phone connected.
    - Disconnected for 9s (configurable) -> **Locks Screen**.
4.  **🔴 Red (Locked)**: Screen locked. Resets to Gray upon unlock.

### 📥 Installation & Usage

⚠️ Windows 10/11 (x64) only.

#### Option 1: Install via WinGet (Recommended)

Open a terminal (PowerShell / Command Prompt) and run:

```powershell
winget install sLingli.O-Lock
```

Once installed, launch it anytime by running `olock` in the terminal (bundles the self-contained Full build, requiring no separate .NET installation).

- **Upgrade**: `winget upgrade sLingli.O-Lock`
- **Uninstall**: `winget uninstall sLingli.O-Lock`

#### Option 2: Manual Download (Portable)

1. Download the latest archive from the [Releases](https://github.com/sLingli/O-Lock/releases) page and extract it:

| File | Description |
|------|-------------|
| `O-Lock-Lite.zip` | Compact size; requires [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) |
| `O-Lock-Full.zip` | Self-contained, ready to run with no dependencies |

2. Double-click `OLock.exe` to run (portable, no installation needed).

#### Basic Usage

1. **Tray Icon**: A small dot will appear in the system tray indicating the status:
   - ⚪ **Gray**: Waiting for OPPO Connect to start.
   - 🟡 **Yellow**: App started. Waiting for phone connection...
   - 🟢 **Green**: Phone Online & Guarding.
   - 🔴 **Red**: Phone not detected (offline countdown).
2. **Start on Boot**: Right-click the tray icon -> Check **"Start on Boot"**.
3. **Settings**: Right-click the tray icon -> **Settings** to change the process name, offline tolerance, warmup, and more.
   All settings live in the registry under `HKCU\Software\OLock`. Since **v1.3.2** the `olock.config.json` next to the executable is no longer read. When upgrading from v1.4.x, clear **Allowed IP prefixes** in Settings if you want automatic matching across all private/LAN (`172.16.x`, etc.) and IPv6 networks.

### 🧪 Connection Test (new in v1.4.0)

Right-click the tray icon → **Connection test…** (or double-click `OLock.exe` again while running) to verify the tool without waiting for a real lock:

- **Check now**: Automatically checks when opened, or click to re-check anytime. 🟢 When connected, the matched IP and process PID are shown; 🔴 when not, a diagnosis is given (main process not running / no established connection / remote IP doesn't look like the phone).
- **Disconnect test**: Once the phone is online, start it from the guide inside the window. The test runs the **real monitoring pipeline** (offline countdown, tray icon turns red), but only **simulates** the lock/sleep command when it fires — **the screen never locks and the PC never sleeps**, and monitoring safely waits for the phone to reconnect before resuming lock guard.

### 🔄 Check for Updates & Auto-Update (new in v1.5.0)

- **Silent startup check**: Checks GitHub Releases once in the background after startup (can be toggled via **Check for updates on startup** in **Settings**). Stays completely silent when up to date or offline, and shows a tray notification when a new release is available.
- **One-click in-app self-update**: Right-click the tray icon → **Check for updates…** to view release notes, automatically match your current `Lite` or `Full` package, download with progress, replace `OLock.exe` in place, and seamlessly restart.

### Contributors
**Github Copilot**
