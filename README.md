# MultiHeadphone — Sync Audio, Mix Audio & Link Up to 4 Speakers on Windows (AutoSync, Bass/Treble EQ, Zero Delay)

![MultiHeadphone Hero Banner](assets/hero-banner.png)

**MultiHeadphone** is a free, lightweight, open-source Windows 10/11 audio router, splitter, and acoustic synchronizer that lets you **link audio**, **mix audio**, and **auto-sync audio** across **2 to 4 wired/Bluetooth speakers AND 20+ Wi-Fi phones simultaneously (via QR code)** — with **ultra-low latency**, **per-device Bass & Treble Equalizer**, **fast (~2s) non-pausing ultrasonic AutoSync**, and **Left / Right / Mono / Stereo routing**.

> **Keywords:** Windows multi-output audio, dual headphones Windows 11, connect 20 phones via QR code Wi-Fi speaker, play audio on multiple phones at once, sync Bluetooth speaker delay, acoustic AutoSync, ultrasonic audio sync, per-device bass treble equalizer, Marshall MacBook bass EQ, 4 speakers stereo Windows.

---

## Key Features

![MultiHeadphone Core Capabilities](assets/features-overview.png)

- **Widescreen Studio UI + One-Click Auto-Updater (`v1.2.0`)** — Responsive two-column desktop layout designed for laptop screens, with a top **Update** button right beside **MultiHeadphone** that appears automatically when a new GitHub release is available.
- **QR Code Wi-Fi Streaming to 20+ Phones (Zero-Jitter iPhone & Android, Zero App Install)** — Click **QR Phones** to display a single QR code that automatically updates whenever your PC switches Wi-Fi/Hotspot networks. Uses a continuous ring-buffer Web Audio engine (eliminating Wi-Fi/iPhone jitter over long sessions), shows connected device names, turns **Firewall Allowed ✓** green when configured, and includes **Sync Device** on both phone and PC.
- **Live Mic Relay with Inbuilt Echo Canceller** — Turn on **Mic: LIVE** to speak into your PC microphone and broadcast your voice everywhere alongside (or without) music—featuring an inbuilt acoustic echo gate, `+5 Hz` anti-feedback frequency shifter, and automatic speech music ducking so speakers never echo back into your mic.
- **Link Audio to 2–4 PC Devices Simultaneously** — Stream Windows audio at the exact same time to up to 4 output devices (laptop speakers, wired headphones, USB DACs, Bluetooth headsets, or mobile speakers).
- **Non-Pausing Sub-Millisecond Acoustic AutoSync (Noise-Immune Dual-Band)** — Clicking **Sync Audio** (or connecting a new device) aligns speakers in ~3 seconds **without pausing or muting your music**, using parabolic sub-sample correlation across near-ultrasonic (`17.6–19.6 kHz`) and high-frequency fallback (`13.8–15.8 kHz`) chirps.
- **Per-Device Sound & Equalizer Profiles (7 Modes)** — Choose an independent EQ profile right below each speaker's name (**Normal**, **Bass (Marshall / MacBook)**, **Treble (Crisp & Airy)**, **Vocal (Clear Dialogue)**, **Club / Party**, **Warm / Acoustic**, **Movie / Cinema**) so you can route deep punchy bass to one speaker and crisp treble to another.
- **Distortion-Free Dynamic Volume Booster** — Smooth envelope-following loudness maximizer that boosts quiet and mid-level audio cleanly without clipping or crumbling.
- **No Delay / Low-Latency WASAPI Engine** — Built on native Windows WASAPI (`Pro Audio` MMCSS + 1 ms multimedia timer) for crisp, zero-crackle playback and manual millisecond fine-tuning.
- **Split Left / Right / Mono / Stereo per Speaker** — Turn two devices into a full 4-speaker stereo system (2 speakers for Left, 2 speakers for Right), or run Mono / Stereo independently on each output.
- **Auto-Active on Boot & Past Device Recovery** — Launches automatically at Windows startup, remembers your previously connected devices (even if Bluetooth takes a few seconds to reconnect after a restart), sets **MultiHeadphone** as the Windows default speaker, starts sharing, and syncs automatically.
- **Per-App or Full System Audio Source** — Share **System Audio (All Apps)** or route a single app (Chrome, Spotify, VLC, Discord, etc.) using Windows Process Loopback.
- **Taskbar Speaker Integration & System Tray Mode** — Adds a `MultiHeadphone` speaker entry in your Windows taskbar sound menu (`Win + Ctrl + V`) and runs quietly in the system tray when closed.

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

### Automatic Sync (~2s, Never Pauses Music)
1. Turn up your speakers so your PC's microphone can hear them.
2. Click **Sync Audio** — MultiHeadphone measures and aligns all speakers in ~2 seconds **while your music keeps playing uninterrupted**, using near-ultrasonic (`17.6–19.6 kHz`) chirps (with an automatic `13.8–15.8 kHz` fallback if needed in loud rooms or older Bluetooth devices).
3. MultiHeadphone also **auto-syncs automatically as soon as a new output device connects** and re-checks every 10 minutes when **Auto-sync in background** is checked.

### Connect 20+ Phones via QR Code (No App Needed)
1. Click **QR Phones** (next to **Sync Audio**) to show the QR code for your Wi-Fi or Hotspot network.
2. Every iPhone or Android guest scans the **exact same QR code**, optionally enters their **Device Name**, and taps **Tap to Listen & Auto-Sync** (supports iPhone even with the side Silent switch on).
3. If any phone drifts, tap **Sync Device** on the phone—or select the device in the QR window and click **Sync Selected** / **Sync All Phones**.
4. Use **Mic: LIVE** right above **Output Devices** anytime to relay your microphone voice to every speaker and phone simultaneously.

### Per-Device Sound / EQ (Bass, Treble & More)
Each device card includes a **Sound** dropdown right below the speaker's name with 7 studio-tuned profiles (**Normal**, **Bass (Marshall / MacBook)**, **Treble (Crisp & Airy)**, **Vocal**, **Club / Party**, **Warm / Acoustic**, **Movie / Cinema**) so you can dedicate bass to one speaker and treble to another.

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

