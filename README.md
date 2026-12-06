# MultiHeadphone

Play your Windows audio on **2 to 4 speakers or headphones at the same time** (wired, Bluetooth, USB, or virtual speakers like spacedesk).

---

## 1. How to Install

1. Open the **`Setup`** folder and double-click **`Install.bat`**.
2. Choose your options:
   - **Create Desktop shortcut** – puts an icon on your Desktop.
   - **Start MultiHeadphone in background when Windows starts** – opens quietly in the system tray when you turn on your PC.
   - **Add "MultiHeadphone" to Windows taskbar speaker list (VB-Cable)** – adds a **MultiHeadphone** speaker option to your Windows sound menu (`Win + Ctrl + V`) so you can start streaming right from the taskbar.
3. Click **Install** (or **Update** if you already installed an older version).
4. After installing, you can open the app anytime by typing **MultiHeadphone** in the Windows Start Menu.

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
   - Click **Share Audio** inside the app — **or** simply open the Windows speaker menu (`Win + Ctrl + V`) and select **MultiHeadphone**.
   - To stop, click **Stop Sharing** — or switch your Windows speaker back to your normal laptop speakers.

---

## 3. Left / Right / Mono / Stereo

Right beside each device name (A, B, C, D) is a 4-button bar:

- **Stereo** – normal left + right sound.
- **Mono** – blends left and right together into both sides.
- **L** – takes the **Left** audio channel and plays it through **both** speakers of that device.
- **R** – takes the **Right** audio channel and plays it through **both** speakers of that device.

*Example:* Set your laptop speakers to **L** and your phone/Bluetooth speaker to **R** to get full 4-speaker stereo (2 speakers for Left, 2 speakers for Right).

---

## 4. How to Sync Speakers (Fix Delay)

Bluetooth and wireless speakers usually have a slight delay compared to wired speakers. You have two easy ways to line them up:

### Automatic Sync (1 click)
1. Turn up your speakers so your PC's microphone can hear them.
2. Click **Sync Audio**.
3. MultiHeadphone will briefly pause music, switch speakers to Stereo, play a few quick chirps on each speaker, calculate the exact delay, restore all your settings (including Left/Right/Mono), and resume sharing automatically.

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
2. Tick what you want to remove (MultiHeadphone, original Double Headphones, and/or the VB-Audio Virtual Cable driver).
3. Click **Uninstall**.
