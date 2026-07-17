# Bonsai.MvCamCtrl

A [Bonsai](https://bonsai-rx.org/) source node for HikRobot (MVS / MvCamCtrl SDK) USB3 and GigE
cameras. Fork of [jfrazao/Bonsai.MvCamCtrl](https://github.com/jfrazao/Bonsai.MvCamCtrl), tested
live on a HikRobot MV-CA013-A0UM.

**Want to install this into Bonsai?** See **[INSTALL.md](INSTALL.md)** — step-by-step, works on
any Windows machine, no build tools required. This repo carries prebuilt packages for exactly
that: `packages/` has the built `Bonsai.MvCamCtrl` NuGet package plus every dependency needed to
get a live camera image in Bonsai from a clean machine.

## What this fork adds over upstream 0.1.0

- New properties: `ParameterFile` (load a saved MVS feature file), `Parameters` (set arbitrary
  GenICam features by name), `FrameRate`, `ExposureTime`, `Gain` (all live-adjustable while
  running), `Width`/`Height` (applied before acquisition starts), and a read-only measured
  `ActualFrameRate`.
- Fixes device enumeration/selection, teardown (removed a second-thread `CloseDevice` race),
  unchecked SDK return codes, and a double memory copy per frame in the original
  `MvCamCtrlCapture`.
- Retries `OpenDevice` up to 3 times (500 ms apart) to tolerate a device still being released by
  a just-stopped workflow.
- A watchdog that detects and corrects a HikRobot firmware quirk where the camera's own
  `AcquisitionFrameRate` limiter can silently disengage mid-stream (see Known issues below).

## Properties

| Property | Type | Description |
|---|---|---|
| `Index` | `int?` | Camera index to open when `SerialNumber` is not set. |
| `SerialNumber` | `string` | Serial number of the camera to open; takes priority over `Index`. |
| `ParameterFile` | `string` | Optional path to a feature file (from MVS or `FeatureSave`), applied right after the device opens, before everything else below. |
| `Parameters` | `List<CameraParameter>` | Arbitrary GenICam features by name (`Name`/`Value`), applied after `ParameterFile`. |
| `FrameRate` | `float?` | Target frame rate in Hz. Null = free-run. Live-adjustable. |
| `ExposureTime` | `float?` | Exposure time in microseconds. Null = continuous auto-exposure. Live-adjustable. |
| `Gain` | `float?` | Gain in dB. Null = continuous auto-gain. Live-adjustable. |
| `Width` | `int?` | Image width in pixels. Applied only before acquisition starts. |
| `Height` | `int?` | Image height in pixels. Applied only before acquisition starts. |
| `ActualFrameRate` | `double` (read-only) | Measured frame rate over the last 30 delivered frames. |

## Building from source

Requires the .NET 8 SDK (builds a `net472` package via
`Microsoft.NETFramework.ReferenceAssemblies`, so no full .NET Framework install is needed) and
HikRobot's `MvCamCtrl.Net` NuGet package as a build-time dependency (fetched automatically from
nuget.org — see [INSTALL.md](INSTALL.md#a-note-on-mvcamctrlnet) for why it isn't mirrored here).

```
dotnet build -c Release
dotnet pack -c Release -o packages
```

## License

MIT (see [LICENSE](LICENSE)), plus the HikRobot MvCamCtrl SDK's own end-user license agreement,
reproduced in full inside the same file as upstream requires. Modifications in this fork are
Copyright (c) 2026 Pavel Itskov.

## Known issues

- **Camera firmware quirk:** the MV-CA013-A0UM's `AcquisitionFrameRate` limiter can silently
  disengage at a random time while streaming (registers still read back correct). The node
  detects this from the measured delivery rate and re-asserts the limit within ~1 s, logging
  `frame-rate limit re-asserted` to stderr. Expect at worst a 1–2 s rate transient at fault onset;
  grep stderr for that phrase to find affected epochs.
- **Tip for hard rate guarantees:** setting `ExposureTime` ≈ 1e6/FrameRate µs (e.g. 33333 µs for
  30 fps) physically caps the rate at the sensor level, independent of the limiter.
- **`ParameterFile`** (FeatureLoad of a full .mfs dump): under investigation — after loading a
  full camera config, frame delivery can stall silently after a few seconds. Prefer the
  `Parameters` collection for individual features until resolved.
