# Installing Bonsai.MvCamCtrl into Bonsai

Adds the `MvCamCtrlCapture` source node to any Bonsai-rx install, for HikRobot USB3/GigE cameras
(tested on the MV-CA013-A0UM). See [README.md](README.md) for the full property reference and
known issues.

## What's in this repo

`packages/` — 5 NuGet packages, pinned to the exact versions this module was built and verified
against:

| Package | Version | What it is |
|---|---|---|
| `Bonsai.MvCamCtrl` | 0.2.1 | The camera module itself (built from this repo's source) |
| `Bonsai.Core` | 2.9.1 | Bonsai's node/workflow engine |
| `OpenCV.Net` | 3.4.2 | Image type (`IplImage`) the camera node emits |
| `Bonsai.Vision` | 2.9.1 | Recommended: `VideoWriter`, `ConvertColor`, and other image nodes |
| `Bonsai.Vision.Design` | 2.9.1 | Recommended: the live image visualizer |

A sixth dependency, `MvCamCtrl.Net` (HikRobot's .NET SDK wrapper), is **not** bundled here — see
[A note on MvCamCtrl.Net](#a-note-on-mvcamctrlnet) below for why, and don't worry: Step 3 handles
it automatically.

## Step 0 — Install the HikRobot MVS software (required, not optional)

Bonsai and this package only talk to your camera through a native Windows driver + runtime DLL
(`MvCameraControl.dll`) that ships with HikRobot's own **MVS** (Machine Vision Software), not
through NuGet. Without it, Windows won't even recognize the camera as a device — no amount of
Bonsai configuration substitutes for this step.

1. Download MVS from the official HikRobot download center:
   **https://www.hikrobotics.com/en/machinevision/service/download/**
   (registration may be required; pick the Windows client). Any recent 4.x release works — the
   underlying C API this module calls is kept backward-compatible.
2. Install it, plug in the camera, and open the bundled **MVS Client / Viewer**. Confirm the
   camera appears and you can see a live image *there* first. This isolates driver/USB problems
   from Bonsai problems — if MVS can't see the camera, nothing below will help until that's fixed.
3. **Close the MVS Viewer before running Bonsai.** USB3 Vision cameras allow only one exclusive
   connection at a time; MVS and Bonsai can't both hold the camera open.

## Step 1 — Have a Bonsai editor

Any Bonsai 2.7.1 or newer works (tested on 2.9.1). If you don't already have one:

1. Download the portable zip from the official releases:
   `https://github.com/bonsai-rx/bonsai/releases` (get the `Bonsai.zip` asset, not the `-Setup.exe`
   installer, if you want a self-contained folder you can copy around).
2. Extract it anywhere, e.g. `C:\Bonsai\`.
3. Launch `Bonsai.exe` once and let it finish its first-run bootstrap (downloads its own core
   packages from nuget.org). Close it when the editor opens cleanly.

## Step 2 — Add this repo's packages as a source

1. Get this repo onto the machine — `git clone` it, or download and extract the ZIP from GitHub's
   "Code" button. Either way, note the full path to its `packages\` subfolder.
2. In your Bonsai folder, open (or create) `NuGet.config` and add that folder as a source, plus
   nuget.org (needed for `MvCamCtrl.Net`, see below). If the file doesn't exist, create it with
   exactly this content (adjust the path in the first `value` to wherever you cloned this repo):

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <configuration>
     <packageSources>
       <add key="Bonsai.MvCamCtrl" value="C:\path\to\Bonsai.MvCamCtrl\packages" />
       <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
     </packageSources>
   </configuration>
   ```

   If `NuGet.config` already exists, just add the two `<add key=... />` lines inside the existing
   `<packageSources>` block — don't remove what's already there.

## Step 3 — List the packages

Open `Bonsai.config` in your Bonsai folder (same folder as `Bonsai.exe`) and add these six lines
inside the existing `<Packages>` block (don't remove anything already there — if a package is
already listed at a different version, leave the higher one):

```xml
<Package id="Bonsai.MvCamCtrl" version="0.2.1" />
<Package id="MvCamCtrl.Net" version="4.0.0" />
<Package id="Bonsai.Core" version="2.9.1" />
<Package id="OpenCV.Net" version="3.4.2" />
<Package id="Bonsai.Vision" version="2.9.1" />
<Package id="Bonsai.Vision.Design" version="2.9.1" />
```

`MvCamCtrl.Net` isn't in this repo's `packages\` folder, but listing it here is still correct —
Bonsai's bootstrapper resolves an exact-version reference like this straight from nuget.org
(confirmed working), so it downloads automatically in the next step as long as the machine has
internet access for that one launch.

## Step 4 — Launch and verify

1. Start `Bonsai.exe`. On first launch after the config edit, it detects the listed packages are
   missing and restores them automatically — five from this repo's `packages\` folder, one
   (`MvCamCtrl.Net`) from nuget.org.
2. Once the editor opens, press `Ctrl+E` and type `MvCam` — **MvCamCtrlCapture** should appear
   under Source. If it doesn't, see Troubleshooting below.
3. Sanity-check with a live image: drag `MvCamCtrlCapture` onto the canvas, press **Start** (▶ or
   F5), then right-click the node — the visualizer (defaults to the image viewer once
   `Bonsai.Vision.Design` is installed) should pop up showing the live camera feed.

## Troubleshooting

- **Node doesn't appear in the toolbox at all.** The bootstrap restore didn't run or failed.
  Check that the path in `NuGet.config`'s `Bonsai.MvCamCtrl` source is correct and that Bonsai's
  own `Packages\` folder is writable (a portable install works fine; an install under
  `C:\Program Files\` may need Bonsai run as administrator once, to populate `Packages\`).
- **Only `MvCamCtrl.Net` failed to restore** (everything else works, but the node still won't
  load). No internet access on this machine for that one launch — download it manually from
  `https://api.nuget.org/v3-flatcontainer/mvcamctrl.net/4.0.0/mvcamctrl.net.4.0.0.nupkg`
  elsewhere, copy it into this repo's `packages\` folder (or anywhere already listed as a
  source), and relaunch.
- **"No HikRobot cameras found" when you press Start.** This is a driver/hardware issue, not a
  Bonsai issue — go back to Step 0 and confirm the MVS Viewer itself can see the camera.
- **"Open device failed" / access-denied style error.** Something else has the camera open
  exclusively — almost always the MVS Viewer left running. Close it and retry.
- **Frame rate randomly jumps way above what you set, then settles back down.** Known HikRobot
  firmware quirk — the node self-corrects within about a second (see README's Known issues). Not
  a bug to chase.
- **Loading a full camera-config file via the `ParameterFile` property stalls the stream.** Known
  open issue — use the `Parameters` list for individual settings instead until it's fixed.

## A note on MvCamCtrl.Net

`MvCamCtrl.Net` is a third-party NuGet package (not published by HikRobot or by this repo) that
wraps the native HikRobot SDK for .NET. It's currently *unlisted* on nuget.org — hidden from
search, but still resolvable by an exact version reference, which is how Step 3 uses it. It
carries no visible license statement of its own, and it was unlisted by its publisher for reasons
this repo doesn't know — so rather than mirror a copy of someone else's package with unclear
redistribution terms, this repo just references it by exact version and lets NuGet fetch it
directly from its original source. If nuget.org ever stops serving that exact version, the
Troubleshooting section above has a direct fallback link.
