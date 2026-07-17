using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Bonsai;
using MvCamCtrl.NET;
using MvCamCtrl.NET.CameraParams;
using OpenCV.Net;

namespace Bonsai.MvCamCtrl
{
    /// <summary>
    /// Represents an operator that acquires a sequence of images from a HikRobot camera
    /// using the MvCamCtrl api.
    /// </summary>
    [XmlType(Namespace = Constants.XmlNamespace)]
    [Description("Acquires a sequence of images from a HikRobot camera using the MvCamCtrl api.")]
    public class MvCamCtrlCapture : Source<IplImage>
    {
        volatile float actualFrameRate;

        public MvCamCtrlCapture()
        {
            Parameters = new List<CameraParameter>();
        }

        [Description("The optional index of the camera from which to acquire images.")]
        public int? Index { get; set; }

        [Description("The optional serial number of the camera from which to acquire images.")]
        public string SerialNumber { get; set; }

        [Description("Optional path to a camera feature file (exported from MVS or saved via FeatureSave). Applied first, before other properties, right after the device opens.")]
        [Editor(DesignTypes.OpenFileNameEditor, DesignTypes.UITypeEditor)]
        [FileNameFilter("Feature files|*.mfs;*.ini;*.txt|All files|*.*")]
        public string ParameterFile { get; set; }

        [Description("Generic camera settings applied after ParameterFile: any GenICam feature by name (see the MVS client feature tree), e.g. Name=Gamma Value=0.7, Name=PixelFormat Value=Mono8.")]
        public List<CameraParameter> Parameters { get; set; }

        [Description("Target frame rate in Hz. Null = free-run at maximum. Applies live while running.")]
        public float? FrameRate { get; set; }

        [Description("Exposure time in microseconds. Null = continuous auto-exposure. Applies live while running.")]
        public float? ExposureTime { get; set; }

        [Description("Gain in dB. Null = continuous auto-gain. Applies live while running.")]
        public float? Gain { get; set; }

        [Description("Optional image width in pixels, rounded down onto the camera's increment grid. Applied only before acquisition starts; changes while running are ignored.")]
        public int? Width { get; set; }

        [Description("Optional image height in pixels, rounded down onto the camera's increment grid. Applied only before acquisition starts; changes while running are ignored.")]
        public int? Height { get; set; }

        [XmlIgnore]
        [Browsable(true)]
        [ReadOnly(true)]
        [Description("Measured frame rate over the last 30 delivered frames. Zero when not running.")]
        public double ActualFrameRate
        {
            get { return Math.Round((double)actualFrameRate, 2); }
        }

        public override IObservable<IplImage> Generate()
        {
            return Generate(Observable.Return(Unit.Default));
        }

        public IObservable<IplImage> Generate<TSource>(IObservable<TSource> start)
        {
            return Observable.Create<IplImage>((observer, cancellationToken) =>
            {
                return Task.Factory.StartNew(async () =>
                {
                    var camera = new CCamera();
                    var created = false;
                    var opened = false;
                    var grabbing = false;

                    // Per-subscription tracking of the settings most recently written to the
                    // camera, so the grab loop only touches a feature when its value actually
                    // changed (fields would leak state across independent subscriptions).
                    float? appliedFrameRate = null;
                    float? appliedExposureTime = null;
                    float? appliedGain = null;

                    try
                    {
                        // en: enumerate devices and select the one requested via SerialNumber or Index.
                        var devices = new List<CCameraInfo>();
                        ThrowIfError(CSystem.EnumDevices(CSystem.MV_GIGE_DEVICE | CSystem.MV_USB_DEVICE, ref devices), "EnumDevices");
                        if (devices.Count == 0)
                        {
                            throw new InvalidOperationException("MvCamCtrl: no HikRobot cameras found.");
                        }

                        CCameraInfo deviceInfo;
                        var serialNumber = SerialNumber;
                        if (!string.IsNullOrEmpty(serialNumber))
                        {
                            deviceInfo = devices.Find(device => GetSerialNumber(device) == serialNumber);
                            if (deviceInfo == null)
                            {
                                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                                    "MvCamCtrl: no camera with serial number '{0}' among {1} device(s).",
                                    serialNumber, devices.Count));
                            }
                        }
                        else
                        {
                            var index = Index.GetValueOrDefault(0);
                            if (index < 0 || index >= devices.Count)
                            {
                                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                                    "MvCamCtrl: no camera was found at index {0} ({1} device(s) available).",
                                    index, devices.Count));
                            }
                            deviceInfo = devices[index];
                        }

                        ThrowIfError(camera.CreateHandle(ref deviceInfo), "CreateHandle");
                        created = true;

                        // en: retry OpenDevice a few times. A workflow that was just stopped and
                        // restarted may still be tearing down the previous grab task, which can
                        // hold the device for up to ~1 s after StopExecution returns.
                        var openResult = CErrorDefine.MV_OK;
                        for (var attempt = 1; attempt <= 3; attempt++)
                        {
                            openResult = camera.OpenDevice();
                            if (openResult == CErrorDefine.MV_OK)
                            {
                                break;
                            }
                            if (attempt < 3)
                            {
                                await Task.Delay(500);
                            }
                        }
                        ThrowIfError(openResult, "OpenDevice");
                        opened = true;

                        // (0) en: continuous acquisition, no external trigger.
                        ThrowIfError(camera.SetEnumValue("AcquisitionMode", (uint)MV_CAM_ACQUISITION_MODE.MV_ACQ_MODE_CONTINUOUS), "SetEnumValue(AcquisitionMode=Continuous)");
                        ThrowIfError(camera.SetEnumValue("TriggerMode", (uint)MV_CAM_TRIGGER_MODE.MV_TRIGGER_MODE_OFF), "SetEnumValue(TriggerMode=Off)");

                        // (1) en: optional feature file, applied first so explicit properties below can still override it.
                        var parameterFile = ParameterFile;
                        if (!string.IsNullOrEmpty(parameterFile))
                        {
                            var path = Path.IsPathRooted(parameterFile)
                                ? parameterFile
                                : Path.Combine(Environment.CurrentDirectory, parameterFile);
                            if (!File.Exists(path))
                            {
                                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                                    "MvCamCtrl: ParameterFile '{0}' was not found.", path));
                            }
                            ThrowIfError(camera.FeatureLoad(path), "FeatureLoad(" + path + ")");
                        }

                        // (2) en: generic named GenICam features. Failures here throw immediately,
                        // since pre-start configuration must be correct before we ever start grabbing.
                        var parameters = Parameters;
                        if (parameters != null)
                        {
                            foreach (var parameter in parameters)
                            {
                                ApplyGenericParameter(camera, parameter);
                            }
                        }

                        // (3) en: Width/Height only make sense before acquisition starts.
                        if (Width.HasValue)
                        {
                            SetIntFeature(camera, "Width", Width.Value);
                        }
                        if (Height.HasValue)
                        {
                            SetIntFeature(camera, "Height", Height.Value);
                        }

                        // (4) en: FrameRate/ExposureTime/Gain, forced once before the first grab.
                        ApplyDynamicSettings(camera, ref appliedFrameRate, ref appliedExposureTime, ref appliedGain, force: true, throwOnError: true);

                        ThrowIfError(camera.StartGrabbing(), "StartGrabbing");
                        grabbing = true;

                        await start;

                        var frameOut = new CFrameout();
                        var stopwatch = Stopwatch.StartNew();
                        var frameTicks = new Queue<long>(32);
                        var consecutiveFailures = 0;
                        // en: first check at 0.5s, then every 1s. Verification on real hardware showed
                        // the limiter can disengage within the first delivered frame AND mid-run at any
                        // later, unpredictable time (SDK-level repro: onsets from ~3s to ~33s after
                        // start, sometimes relapsing again ~25s after a fix). A 2s-only cadence left a
                        // real gap: one live run had the fault start just after a check, so the next
                        // check (2s later) plus recovery time ran past the end of a 10s test. 0.5/1s is
                        // still cheap (a handful of extra reads/s on a 30 Hz stream) and shrinks both the
                        // worst-case detection delay and the window where a short test can catch the
                        // camera "mid-recovery". It does not change the measurement semantics of the
                        // public ActualFrameRate property (still a 30-frame rolling average).
                        var nextWatchdogCheck = TimeSpan.FromSeconds(0.5);
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            // en: live-apply FrameRate/ExposureTime/Gain edits made while running.
                            // Failures here must not tear down an otherwise healthy acquisition.
                            ApplyDynamicSettings(camera, ref appliedFrameRate, ref appliedExposureTime, ref appliedGain, force: false, throwOnError: false);

                            // en: defense in depth against the camera's frame-rate limiter silently
                            // disengaging on its own (see CheckFrameRateWatchdog). Cheap - two reads
                            // every ~1s after the first check, gated on the same stopwatch already used
                            // for fps measurement.
                            if (FrameRate.HasValue && stopwatch.Elapsed >= nextWatchdogCheck)
                            {
                                CheckFrameRateWatchdog(camera, FrameRate.Value, actualFrameRate, frameTicks.Count);
                                nextWatchdogCheck = stopwatch.Elapsed + TimeSpan.FromSeconds(1);
                            }

                            var rc = camera.GetImageBuffer(ref frameOut, 1000);
                            if (rc != CErrorDefine.MV_OK)
                            {
                                consecutiveFailures++;
                                if (consecutiveFailures >= 10)
                                {
                                    throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                                        "MvCamCtrl: GetImageBuffer failed {0} times in a row (last error 0x{1:X8}).",
                                        consecutiveFailures, rc));
                                }
                                // en: a 1 s timeout is normal when running at a low frame rate; nothing was allocated to free.
                                continue;
                            }
                            consecutiveFailures = 0;

                            try
                            {
                                var output = ConvertFrame(frameOut);

                                var now = stopwatch.ElapsedTicks;
                                frameTicks.Enqueue(now);
                                if (frameTicks.Count > 31)
                                {
                                    frameTicks.Dequeue();
                                }
                                if (frameTicks.Count >= 2)
                                {
                                    actualFrameRate = (float)((frameTicks.Count - 1) * (double)Stopwatch.Frequency / (now - frameTicks.Peek()));
                                }

                                observer.OnNext(output);
                            }
                            finally
                            {
                                LogIfError(camera.FreeImageBuffer(ref frameOut), "FreeImageBuffer");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        observer.OnError(ex);
                        throw;
                    }
                    finally
                    {
                        actualFrameRate = 0;

                        // en: cancellation is observed cooperatively by the loop condition above
                        // (bounded by GetImageBuffer's 1 s timeout); teardown always runs on this
                        // same thread, so there is no second-thread CloseDevice race to guard against.
                        if (grabbing)
                        {
                            LogIfError(camera.StopGrabbing(), "StopGrabbing");
                        }
                        if (opened)
                        {
                            LogIfError(camera.CloseDevice(), "CloseDevice");
                        }
                        if (created)
                        {
                            LogIfError(camera.DestroyHandle(), "DestroyHandle");
                        }
                    }
                },
                cancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            });
        }

        void ApplyDynamicSettings(
            CCamera camera,
            ref float? appliedFrameRate,
            ref float? appliedExposureTime,
            ref float? appliedGain,
            bool force,
            bool throwOnError)
        {
            var changed = false;

            var exposureTime = ExposureTime;
            if (force || exposureTime != appliedExposureTime)
            {
                ApplyAutoOrValue(camera, "ExposureAuto", "ExposureTime", exposureTime, throwOnError);
                appliedExposureTime = exposureTime;
                changed = true;
            }

            var gain = Gain;
            if (force || gain != appliedGain)
            {
                ApplyAutoOrValue(camera, "GainAuto", "Gain", gain, throwOnError);
                appliedGain = gain;
                changed = true;
            }

            var frameRate = FrameRate;
            if (force || frameRate != appliedFrameRate)
            {
                ApplyFrameRate(camera, frameRate, throwOnError);
                appliedFrameRate = frameRate;
                changed = true;
            }

            if (changed)
            {
                // en: diagnostic only, and only an INITIAL prediction: ResultingFrameRate reflects
                // exposure- and bandwidth-imposed caps that AcquisitionFrameRate alone cannot
                // predict, but auto-exposure/auto-gain have not settled yet at this point (observed
                // in verification: predicted 145.9 Hz here, settled to 61.5 Hz once exposure
                // converged). Treat this number as a rough first estimate, not the steady-state rate.
                var resultingFrameRate = new CFloatValue();
                if (camera.GetFloatValue("ResultingFrameRate", ref resultingFrameRate) == CErrorDefine.MV_OK)
                {
                    Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "MvCamCtrl: initial resulting frame rate prediction after settings change: {0:0.###} Hz (auto-exposure/gain not yet settled; actual rate may differ).",
                        resultingFrameRate.CurValue));
                }
            }
        }

        // en: the camera's own internal frame-rate limiter has been observed (SDK-level repro) to
        // silently disengage on its own - actual delivered fps jumps to a fixed ~3.5-4.5x the
        // programmed target - while AcquisitionFrameRateEnable/AcquisitionFrameRate keep reading
        // back exactly as programmed. So this checks two independent signals: the control
        // registers themselves (cheap, matches the failure mode this style of watchdog usually
        // guards against) AND the actually-measured delivered fps already tracked by the grab loop
        // (free - no extra camera round trip). Only the second signal fired in most reproductions
        // observed on this camera/firmware, but the first is kept as a harmless, cheap second line
        // of defense in case a different condition really does reset the registers.
        //
        // The measured-fps check needs care: a 30-frame rolling window taken right at startup, or
        // right after a burst of buffered frames flushes through, can transiently read well above
        // target with no real fault present (observed live: 36.1 fps against a 30 Hz target from a
        // startup burst). Since every genuine fault observed has been at least ~3.3x target, the
        // threshold has a lot of room to sit well clear of normal jitter: 1.75x. minSamples guards
        // the same failure mode from the other side, refusing to trust the estimate until the
        // rolling window is substantially full.
        static void CheckFrameRateWatchdog(CCamera camera, float targetFrameRate, float measuredFrameRate, int measuredSampleCount)
        {
            const int minSamples = 24;

            var enable = false;
            var enableRc = camera.GetBoolValue("AcquisitionFrameRateEnable", ref enable);
            var rateInfo = new CFloatValue();
            var rateRc = camera.GetFloatValue("AcquisitionFrameRate", ref rateInfo);

            var registersDrifted = enableRc == CErrorDefine.MV_OK && rateRc == CErrorDefine.MV_OK &&
                (!enable || Math.Abs(rateInfo.CurValue - targetFrameRate) > 0.5f);
            var measuredTooFast = measuredSampleCount >= minSamples && measuredFrameRate > targetFrameRate * 1.75f;

            if (registersDrifted || measuredTooFast)
            {
                Report(camera.SetBoolValue("AcquisitionFrameRateEnable", true), "SetBoolValue(AcquisitionFrameRateEnable=true)", throwOnError: false);
                var clamped = ClampFloat(camera, "AcquisitionFrameRate", targetFrameRate);
                Report(camera.SetFloatValue("AcquisitionFrameRate", clamped), "SetFloatValue(AcquisitionFrameRate=" + clamped.ToString(CultureInfo.InvariantCulture) + ")", throwOnError: false);

                Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: frame-rate limit re-asserted (camera dropped it: enable={0}, rate={1:F1}, measuredFps={2:F1}, target={3:F1}).",
                    enable, rateInfo.CurValue, measuredFrameRate, targetFrameRate));
            }
        }

        static void ApplyAutoOrValue(CCamera camera, string autoKey, string valueKey, float? value, bool throwOnError)
        {
            if (value.HasValue)
            {
                // en: the value node is write-locked while its Auto selector is Continuous, so
                // the selector must always be switched off before writing the value.
                Report(camera.SetEnumValue(autoKey, 0), "SetEnumValue(" + autoKey + "=Off)", throwOnError);
                var clamped = ClampFloat(camera, valueKey, value.Value);
                Report(camera.SetFloatValue(valueKey, clamped), "SetFloatValue(" + valueKey + "=" + clamped.ToString(CultureInfo.InvariantCulture) + ")", throwOnError);
            }
            else
            {
                Report(camera.SetEnumValue(autoKey, 2), "SetEnumValue(" + autoKey + "=Continuous)", throwOnError);
            }
        }

        static void ApplyFrameRate(CCamera camera, float? value, bool throwOnError)
        {
            if (value.HasValue)
            {
                Report(camera.SetBoolValue("AcquisitionFrameRateEnable", true), "SetBoolValue(AcquisitionFrameRateEnable=true)", throwOnError);
                var clamped = ClampFloat(camera, "AcquisitionFrameRate", value.Value);
                Report(camera.SetFloatValue("AcquisitionFrameRate", clamped), "SetFloatValue(AcquisitionFrameRate=" + clamped.ToString(CultureInfo.InvariantCulture) + ")", throwOnError);
            }
            else
            {
                Report(camera.SetBoolValue("AcquisitionFrameRateEnable", false), "SetBoolValue(AcquisitionFrameRateEnable=false)", throwOnError);
            }
        }

        static void Report(int returnCode, string context, bool throwOnError)
        {
            if (throwOnError)
            {
                ThrowIfError(returnCode, context);
            }
            else
            {
                LogIfError(returnCode, context);
            }
        }

        static void ApplyGenericParameter(CCamera camera, CameraParameter parameter)
        {
            var name = parameter != null ? parameter.Name : null;
            if (string.IsNullOrEmpty(name))
            {
                throw new InvalidOperationException("MvCamCtrl: a Parameters entry is missing a Name.");
            }

            var interfaceType = default(MV_XML_InterfaceType);
            var rc = camera.XML_GetNodeInterfaceType(name, ref interfaceType);
            if (rc != CErrorDefine.MV_OK)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: feature '{0}' was not found (error 0x{1:X8}). Check the spelling against the MVS client feature tree.",
                    name, rc));
            }

            var value = parameter.Value;
            switch (interfaceType)
            {
                case MV_XML_InterfaceType.IFT_IInteger:
                    ThrowIfError(camera.SetIntValue(name, long.Parse(value, CultureInfo.InvariantCulture)), "SetIntValue(" + name + "=" + value + ")");
                    break;
                case MV_XML_InterfaceType.IFT_IFloat:
                    ThrowIfError(camera.SetFloatValue(name, float.Parse(value, CultureInfo.InvariantCulture)), "SetFloatValue(" + name + "=" + value + ")");
                    break;
                case MV_XML_InterfaceType.IFT_IEnumeration:
                    ThrowIfError(camera.SetEnumValueByString(name, value), "SetEnumValueByString(" + name + "=" + value + ")");
                    break;
                case MV_XML_InterfaceType.IFT_IBoolean:
                    ThrowIfError(camera.SetBoolValue(name, bool.Parse(value)), "SetBoolValue(" + name + "=" + value + ")");
                    break;
                case MV_XML_InterfaceType.IFT_IString:
                    ThrowIfError(camera.SetStringValue(name, value), "SetStringValue(" + name + "=" + value + ")");
                    break;
                case MV_XML_InterfaceType.IFT_ICommand:
                    ThrowIfError(camera.SetCommandValue(name), "SetCommandValue(" + name + ")");
                    break;
                default:
                    throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                        "MvCamCtrl: feature '{0}' has unsupported interface type {1}. Only Integer, Float, Enumeration, Boolean, String and Command features are supported.",
                        name, interfaceType));
            }
        }

        static void SetIntFeature(CCamera camera, string key, long requested)
        {
            var info = new CIntValue();
            var rc = camera.GetIntValue(key, ref info);
            if (rc != CErrorDefine.MV_OK)
            {
                ThrowIfError(rc, "GetIntValue(" + key + ")");
                return;
            }

            var inc = Math.Max(1, info.Inc);
            var value = requested;
            if (value < info.Min) value = info.Min;
            if (value > info.Max) value = info.Max;
            value = info.Min + (value - info.Min) / inc * inc;

            if (value != requested)
            {
                Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: {0}={1} adjusted to {2} to satisfy Min={3}/Max={4}/Inc={5}.",
                    key, requested, value, info.Min, info.Max, inc));
            }

            ThrowIfError(camera.SetIntValue(key, value), "SetIntValue(" + key + "=" + value + ")");
        }

        static float ClampFloat(CCamera camera, string key, float requested)
        {
            var info = new CFloatValue();
            var rc = camera.GetFloatValue(key, ref info);
            if (rc != CErrorDefine.MV_OK)
            {
                // en: let the subsequent SetFloatValue report the failure with full context.
                return requested;
            }

            var value = requested;
            if (value < info.Min) value = info.Min;
            if (value > info.Max) value = info.Max;

            if (value != requested)
            {
                Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: {0}={1} clamped to {2} to satisfy Min={3}/Max={4}.",
                    key, requested, value, info.Min, info.Max));
            }

            return value;
        }

        static string GetSerialNumber(CCameraInfo info)
        {
            var usb = info as CUSBCameraInfo;
            if (usb != null)
            {
                return usb.chSerialNumber;
            }

            var gige = info as CGigECameraInfo;
            if (gige != null)
            {
                return gige.chSerialNumber;
            }

            return null;
        }

        static IplImage ConvertFrame(CFrameout frameOut)
        {
            var image = frameOut.Image;

            int channels;
            if (image.PixelType == MvGvspPixelType.PixelType_Gvsp_Mono8)
            {
                channels = 1;
            }
            else if (image.PixelType == MvGvspPixelType.PixelType_Gvsp_BGR8_Packed)
            {
                channels = 3;
            }
            else
            {
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: unsupported pixel format 0x{0:X8}. Set PixelFormat=Mono8 or BGR8 (via Parameters, or in the MVS client) before starting acquisition.",
                    (int)image.PixelType));
            }

            var size = new Size(image.Width, image.Height);
            var imageAddr = image.ImageAddr;

            IplImage output;
            if (imageAddr != IntPtr.Zero)
            {
                using (var header = new IplImage(size, IplDepth.U8, channels, imageAddr))
                {
                    output = new IplImage(header.Size, header.Depth, header.Channels);
                    CV.Copy(header, output);
                }
            }
            else
            {
                // en: fallback for SDK builds where ImageAddr is unavailable/zero; copies through
                // the managed byte[] instead of wrapping the native pointer directly.
                var data = image.ImageData;
                output = new IplImage(size, IplDepth.U8, channels);
                var rowBytes = size.Width * channels;
                if (output.WidthStep == rowBytes)
                {
                    Marshal.Copy(data, 0, output.ImageData, data.Length);
                }
                else
                {
                    for (var row = 0; row < size.Height; row++)
                    {
                        Marshal.Copy(data, row * rowBytes, output.ImageData + row * output.WidthStep, rowBytes);
                    }
                }
            }

            return output;
        }

        static void ThrowIfError(int returnCode, string context)
        {
            if (returnCode != CErrorDefine.MV_OK)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: {0} failed with error 0x{1:X8}.", context, returnCode));
            }
        }

        static bool LogIfError(int returnCode, string context)
        {
            if (returnCode != CErrorDefine.MV_OK)
            {
                Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "MvCamCtrl: {0} failed with error 0x{1:X8}.", context, returnCode));
                return false;
            }
            return true;
        }
    }
}
