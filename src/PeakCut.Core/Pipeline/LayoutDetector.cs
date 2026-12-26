using OpenCvSharp;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// LAYOUTS stage. Samples frames from a clip, runs OpenCV face detection, and chooses the best 9:16
/// framing: Streamer split (facecam on top, gameplay underneath), TalkingHead (face-centered 9:16 crop),
/// or Fit (native portrait or blurred-background letterbox).
/// </summary>
public static class LayoutDetector
{
    private const string CascadeUrl =
        "https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_default.xml";

    private static readonly SemaphoreSlim CascadeLock = new(1, 1);

    public static string CascadePath => Path.Combine(AppPaths.Models, "haarcascade_frontalface_default.xml");

    public static async Task<string> EnsureCascadeAsync(CancellationToken ct = default)
    {
        if (File.Exists(CascadePath)) return CascadePath;
        await CascadeLock.WaitAsync(ct);
        try
        {
            if (File.Exists(CascadePath)) return CascadePath;
            await ToolLocator.DownloadFileAsync(CascadeUrl, CascadePath, null, ct);
            return CascadePath;
        }
        finally { CascadeLock.Release(); }
    }

    public static async Task<LayoutPlan> DetectAsync(
        string videoPath,
        double startSec,
        double endSec,
        LayoutMode requested,
        CancellationToken ct = default)
    {
        var info = await Fetcher.ProbeAsync(videoPath, ct);
        int w = info.Width, h = info.Height;

        // Already vertical (9:16-ish)
        if (h >= w && requested is LayoutMode.Auto or LayoutMode.Fit)
        {
            return new LayoutPlan
            {
                Mode = LayoutMode.Fit,
                SourceWidth = w,
                SourceHeight = h,
                Reason = "Source is already vertical (portrait)."
            };
        }

        if (requested == LayoutMode.Fit)
        {
            return new LayoutPlan
            {
                Mode = LayoutMode.Fit,
                SourceWidth = w,
                SourceHeight = h,
                Reason = "Fit mode requested."
            };
        }

        var cascadeFile = await EnsureCascadeAsync(ct);
        var faces = await Task.Run(() => SampleFaces(videoPath, startSec, endSec, cascadeFile, ct), ct);

        return PlanFromFaces(w, h, faces, requested);
    }

    /// <summary>Pure geometry helper (unit-testable without video files).</summary>
    public static LayoutPlan PlanFromFaces(int w, int h, IReadOnlyList<RectI> faces, LayoutMode requested)
    {
        if (faces.Count == 0)
        {
            if (requested == LayoutMode.TalkingHead)
            {
                return new LayoutPlan
                {
                    Mode = LayoutMode.TalkingHead,
                    SourceWidth = w,
                    SourceHeight = h,
                    Primary = CenteredPortraitCrop(w, h, w / 2),
                    FacesSeen = 0,
                    Reason = "No face found; using center 9:16 crop."
                };
            }
            return new LayoutPlan
            {
                Mode = LayoutMode.Fit,
                SourceWidth = w,
                SourceHeight = h,
                FacesSeen = 0,
                Reason = "No face detected; using blurred-background fit."
            };
        }

        // Compute median face box to ignore single-frame false positives
        var medX = Median(faces.Select(f => f.X + f.W / 2.0));
        var medY = Median(faces.Select(f => f.Y + f.H / 2.0));
        var medW = Median(faces.Select(f => (double)f.W));
        var medH = Median(faces.Select(f => (double)f.H));

        // Is the face in a streamer facecam box?
        // Facecams in 16:9 streams sit near the left/right edges (cx < 0.32*w or cx > 0.68*w) and are smaller than a full talking head.
        bool isLandscape = w > h * 1.25;
        bool nearEdge = medX < w * 0.34 || medX > w * 0.66 || medY < h * 0.30 || medY > h * 0.72;
        bool smallFace = medW < w * 0.22;
        bool isStreamer = requested == LayoutMode.Streamer || (requested == LayoutMode.Auto && isLandscape && nearEdge && smallFace);

        if (isStreamer && isLandscape)
        {
            // Expand face box to capture the facecam frame (target aspect ~1080:768 = 1.406)
            double camAspect = 1080.0 / 768.0;
            int camH = (int)Math.Clamp(medH * 2.9, h * 0.22, h * 0.55);
            int camW = (int)Math.Round(camH * camAspect);
            if (camW > w) { camW = w; camH = (int)(camW / camAspect); }

            int camX = ClampInt((int)Math.Round(medX - camW / 2.0), 0, w - camW);
            int camY = ClampInt((int)Math.Round(medY - camH * 0.45), 0, h - camH);
            var camRect = Even(new RectI(camX, camY, camW, camH), w, h);

            // Gameplay bottom crop (target aspect 1080:1152 = 0.9375)
            double gameAspect = 1080.0 / 1152.0;
            int gameH = h;
            int gameW = (int)Math.Round(gameH * gameAspect);
            if (gameW > w) { gameW = w; gameH = (int)(gameW / gameAspect); }
            int gameX = (w - gameW) / 2;
            int gameY = (h - gameH) / 2;
            var gameRect = Even(new RectI(gameX, gameY, gameW, gameH), w, h);

            return new LayoutPlan
            {
                Mode = LayoutMode.Streamer,
                SourceWidth = w,
                SourceHeight = h,
                Primary = camRect,
                Secondary = gameRect,
                FacesSeen = faces.Count,
                Reason = $"Facecam detected at ({(int)medX},{(int)medY}); stacking cam over gameplay."
            };
        }

        // Talking head: 9:16 crop centered horizontally on the face
        var crop = CenteredPortraitCrop(w, h, (int)Math.Round(medX));
        return new LayoutPlan
        {
            Mode = LayoutMode.TalkingHead,
            SourceWidth = w,
            SourceHeight = h,
            Primary = crop,
            FacesSeen = faces.Count,
            Reason = $"Primary face centered at x={(int)medX}; 9:16 face-tracked crop."
        };
    }

    private static List<RectI> SampleFaces(string videoPath, double startSec, double endSec, string cascadeFile, CancellationToken ct)
    {
        var results = new List<RectI>();
        using var cap = new VideoCapture(videoPath);
        if (!cap.IsOpened()) return results;

        using var cascade = new CascadeClassifier(cascadeFile);
        if (cascade.Empty()) return results;

        double span = Math.Max(1.0, endSec - startSec);
        int samples = 10;
        using var frame = new Mat();
        using var gray = new Mat();

        for (int i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = startSec + span * (i + 0.5) / samples;
            cap.Set(VideoCaptureProperties.PosMsec, t * 1000.0);
            if (!cap.Read(frame) || frame.Empty()) continue;

            // Downscale for fast detection
            double scale = frame.Width > 960 ? 960.0 / frame.Width : 1.0;
            using var small = scale < 1.0 ? frame.Resize(new Size((int)(frame.Width * scale), (int)(frame.Height * scale))) : frame.Clone();
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.EqualizeHist(gray, gray);

            var detected = cascade.DetectMultiScale(gray, 1.15, 5, HaarDetectionTypes.ScaleImage, new Size(28, 28));
            if (detected.Length == 0) continue;

            // Take the largest face in this frame
            var best = detected.OrderByDescending(r => r.Width * r.Height).First();
            results.Add(new RectI(
                (int)Math.Round(best.X / scale),
                (int)Math.Round(best.Y / scale),
                (int)Math.Round(best.Width / scale),
                (int)Math.Round(best.Height / scale)));
        }

        return results;
    }

    private static RectI CenteredPortraitCrop(int w, int h, int centerX)
    {
        int cropH = h;
        int cropW = (int)Math.Round(cropH * 9.0 / 16.0);
        if (cropW > w) { cropW = w; cropH = (int)Math.Round(cropW * 16.0 / 9.0); }
        int x = ClampInt(centerX - cropW / 2, 0, w - cropW);
        int y = (h - cropH) / 2;
        return Even(new RectI(x, y, cropW, cropH), w, h);
    }

    private static RectI Even(RectI r, int maxW, int maxH)
    {
        int w = Math.Max(2, r.W & ~1);
        int h = Math.Max(2, r.H & ~1);
        int x = ClampInt(r.X & ~1, 0, Math.Max(0, maxW - w));
        int y = ClampInt(r.Y & ~1, 0, Math.Max(0, maxH - h));
        return new RectI(x, y, Math.Min(w, maxW), Math.Min(h, maxH));
    }

    private static int ClampInt(int v, int min, int max) => Math.Max(min, Math.Min(max, v));

    private static double Median(IEnumerable<double> vals)
    {
        var arr = vals.OrderBy(x => x).ToArray();
        if (arr.Length == 0) return 0;
        int m = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[m] : (arr[m - 1] + arr[m]) / 2.0;
    }
}
