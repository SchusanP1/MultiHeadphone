# MultiHeadphone — Sync Audio, Mix Audio & Link Multiple Speakers on Windows (Low Latency / No Delay)

**MultiHeadphone** is a free, lightweight, open-source Windows 10/11 desktop app that lets you **link audio**, **mix audio**, and **sync audio** across **2 to 4 headphones or speakers at the same time** — wired, AUX, USB, Bluetooth, or virtual speakers — with **no delay / ultra-low latency**, **per-device Left / Right / Mono / Stereo routing**, and **1-click automatic acoustic audio sync**.

## Download (100% Offline — No Internet Needed After Download)

| Download | Best For |
|---|---|
| **[MultiHeadphone-Setup.exe](https://github.com/SchusanP1/MultiHeadphone/releases/latest/download/MultiHeadphone-Setup.exe)** | **1-click automatic installer** — double-click to install MultiHeadphone + Start Menu + optional taskbar speaker (all bundled offline inside one `.exe`). |
| **[MultiHeadphone-v1.0.0-Complete.zip](https://github.com/SchusanP1/MultiHeadphone/releases/latest/download/MultiHeadphone-v1.0.0-Complete.zip)** | **Complete offline pack** — includes `MultiHeadphone-Setup.exe`, portable `MultiHeadphone.exe`, `Setup/`, `Drivers/`, and the full C# `src/` source code. |
| **[MultiHeadphone.exe](https://github.com/SchusanP1/MultiHeadphone/releases/latest/download/MultiHeadphone.exe)** | **Portable app** — run directly with zero installation. |

> Or browse all downloads on the **[Releases page](https://github.com/SchusanP1/MultiHeadphone/releases/latest)**.

---

## Key Features

- **Link Audio to 2–4 Devices at Once** — Play Windows audio simultaneously on laptop speakers, wired headphones, USB DACs, Bluetooth headsets, or virtual speakers.
- **1-Click Sync Audio (Automatic Latency Sync)** — Uses your PC's microphone and acoustic chirp cross-correlation to measure and eliminate delay between speakers automatically.
- **No Delay / Low-Latency WASAPI Engine** — Built on native Windows WASAPI (`Pro Audio` MMCSS + 1 ms timer) for crisp, zero-crackle playback and manual millisecond fine-tuning.
- **Split Left / Right / Mono / Stereo per Speaker** — Turn two devices into a full 4-speaker stereo system (2 speakers for Left, 2 speakers for Right), or run Mono / Stereo independently on each output.
- **Per-App or Full System Audio Source** — Share **System Audio (All Apps)** or route a single app (Chrome, Spotify, VLC, Discord, etc.) using Windows Process Loopback.
- **Taskbar Speaker Integration** — Optional `MultiHeadphone` speaker entry in your Windows taskbar sound menu (`Win + Ctrl + V`) that auto-starts streaming when selected.
- **Classic Native Windows UI** — Automatically follows your Windows Light or Dark system theme and runs quietly in the system tray when closed.

---

## 1. How to Install (100% Offline Pack — No Internet Needed)

Everything needed is already bundled in this repository (including `MultiHeadphone.exe` and the unmodified official `Drivers/VBCABLE_Driver_Pack46.zip` virtual speaker driver), so once you download or clone this repo, **you do not need an internet connection to install or run**.

1. Open the **`Setup`** folder and double-click **`Install.bat`**.
2. Choose your options:
   - **Create Desktop shortcut** – puts an icon on your Desktop.
   - **Start MultiHeadphone in background when Windows starts** – opens quietly in the system tray when you turn on your PC.
   - **Add "MultiHeadphone" to Windows taskbar speaker list (VB-Cable)** – adds a **MultiHeadphone** speaker option to your Windows sound menu (`Win + Ctrl + V`) so you can start streaming right from the taskbar.
3. Click **Install** (or **Update** if you already installed an older version).
4. After installing, open the app anytime by typing **MultiHeadphone** in the Windows Start Menu.

> **Tip:** To pin it to the taskbar, search **MultiHeadphone** in the Start Menu, right-click it, and choose **Pin to taskbar**.

---

## 2. How to Use

1. **Choose Audio Source** (top dropdown):
   - Leave it on **System Audio (All Apps)** to share everything on your PC, or pick a single app (like Chrome or Spotify).
   - Tick **Show all** if you want to see all open apps and microphone inputs.
2. **Choose Output Devices**:
   - Pick your speakers or headphones in the dropdowns (Device A, Device B).
   - Click **+ Add device** to add up to 4 devices. Newly plugged-in AUX, USB, or Bluetooth headphones appear automatically.
3. **Start Streaming**:
   - Click **Share Audio** inside the app — **or** open the Windows speaker menu (`Win + Ctrl + V`) and select **MultiHeadphone**.
   - To stop, click **Stop Sharing** — or switch your Windows speaker back to your normal laptop speakers.

---

## 3. Left / Right / Mono / Stereo

Right beside each device name (A, B, C, D) is a 4-button bar:

- **Stereo** – normal left + right sound.
- **Mono** – blends left and right together into both sides.
- **L** – takes the **Left** audio channel and plays it through **both** speakers of that device.
- **R** – takes the **Right** audio channel and plays it through **both** speakers of that device.

*Example:* Set your laptop speakers to **L** and your second speaker/headphone to **R** to get full 4-speaker stereo (2 speakers for Left, 2 speakers for Right).

---

## 4. How to Sync Speakers (Fix Delay)

Wireless or virtual speakers can have a slight delay compared to wired speakers. You have two easy ways to sync them:

### Automatic Sync (1 click)
1. Turn up your speakers so your PC's microphone can hear them.
2. Click **Sync Audio**.
3. MultiHeadphone briefly pauses music, switches speakers to Stereo, plays a few quick chirps on each speaker, calculates the exact delay, restores all your settings (including Left/Right/Mono), and resumes sharing automatically.

### Manual Fine-Tuning
1. Click **Test** to play a simultaneous beep and steady tone on all speakers.
2. Drag the **Latency** slider (or type an exact number in milliseconds) on the faster speaker until both speakers beep at the exact same instant.
3. Click **Stop Test** when done.

---

## 5. Running in the Background & Quitting

- Clicking the **`X`** button at the top-right **minimizes MultiHeadphone to the system tray** (near the Windows clock) so your audio keeps playing in the background.
- Click **MultiHeadphone** in the Start Menu (or double-click the tray icon) to bring the window back.
- To close the app completely, click the **Quit** button in the bottom-right corner (or right-click the tray icon → **Quit**).

---

## 6. How to Uninstall

1. Open the **`Setup`** folder and double-click **`Uninstall.bat`**.
2. Tick what you want to remove (MultiHeadphone and/or the VB-Audio Virtual Cable driver).
3. Click **Uninstall**.

---

## Build from Source

Requires Windows 10/11 (uses the built-in .NET Framework 4 C# compiler — no Visual Studio or SDK download needed):

```powershell
powershell -ExecutionPolicy Bypass -File .\Build.ps1
```

---

## Credits & Third-Party Driver Notice

- **VB-Audio Virtual Cable (`Drivers/VBCABLE_Driver_Pack46.zip`)** is included unmodified as-is for optional offline installation of the virtual taskbar speaker.
  - Origin of VB-CABLE: https://www.vb-cable.com
  - VB-CABLE is donationware — all participations are welcome.

