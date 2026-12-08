# ExtendDisplay (Windows + Poco M4 Pro 4G over USB)

Ultra-low-latency extended monitor software using **C# (.NET 8) + FFmpeg DXGI** on Windows and **Kotlin + MediaCodec** on Android, connected over USB via **ADB**.

---

## 1. Install Required Free Tools (Windows Laptop)

Open **PowerShell** or **CMD** and run:

```powershell
winget install Microsoft.DotNet.SDK.8
winget install Google.PlatformTools
winget install Gyan.FFmpeg
```

*(Restart your terminal after installing so `dotnet`, `adb`, and `ffmpeg` are in your PATH.)*

---

## 2. Install the Free Virtual Monitor (Windows)

1. Download **Virtual Display Driver (VDD)** from GitHub:  
   `https://github.com/VirtualDrivers/Virtual-Display-Driver/releases`
2. Install it following the release instructions so Windows creates a 2nd virtual display.
3. Open **Windows Display Settings**:
   - Set **Multiple displays** to **Extend these displays**.
   - Set the 2nd display resolution to `2400 x 1080` (or `1920 x 864`) and scaling to **150%–175%**.

---

## 3. Build & Install the Android APK (Zero Laptop Load via GitHub)

1. Create a free GitHub repository and push this entire `ExtendDisplay` folder:
   ```powershell
   git init
   git add .
   git commit -m "Initial ExtendDisplay"
   git branch -M main
   git remote add origin <YOUR_GITHUB_REPO_URL>
   git push -u origin main
   ```
2. Go to your GitHub repo → **Actions** tab → click the **Build Android APK** workflow run.
3. Download the **`ExtendDisplay-debug-apk`** zip and extract `app-debug.apk`.
4. Enable **Developer Options → USB Debugging** on your **Poco M4 Pro 4G**, plug it in via USB-C, and install:
   ```powershell
   adb install -r app-debug.apk
   ```

---

## 4. Run It!

1. Plug your Poco M4 Pro 4G into your laptop via USB.
2. Start the Windows host:
   ```powershell
   cd "d:\Full Stack Projects\ExtendDisplay\windows-host"
   dotnet run
   ```
3. Open the **ExtendDisplay** app on your Poco M4 Pro 4G.  
   Your 2nd monitor will stream over USB at 60 FPS, and touching the phone screen controls the mouse on that monitor.
