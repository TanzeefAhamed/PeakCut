using System.Globalization;
using System.Net;
using System.Text;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Generates a clean standalone HTML Clip Review Sheet (thumbnails, scores, rationales,
/// copyable hook/caption, and "locked until watched" verification) saved in every job folder.
/// </summary>
public static class ReviewSheetGenerator
{
    public static string Write(JobManifest manifest, string jobDir)
    {
        var path = Path.Combine(jobDir, "review.html");
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;

        sb.AppendLine("""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>PeakCut — Clip Review Sheet</title>
<style>
  :root { --bg:#0B0D12; --card:#131722; --border:#23293A; --text:#F3F5F9; --muted:#939EB5; --accent:#2F6BFF; --violet:#7B5CFF; --green:#22C55E; }
  * { box-sizing:border-box; }
  body { margin:0; font-family:'Segoe UI',system-ui,sans-serif; background:var(--bg); color:var(--text); padding:32px; }
  .wrap { max-width:1180px; margin:0 auto; }
  header { display:flex; justify-content:space-between; align-items:flex-end; border-bottom:1px solid var(--border); padding-bottom:18px; margin-bottom:28px; }
  .brand { font-size:13px; letter-spacing:2px; text-transform:uppercase; color:var(--accent); font-weight:700; }
  h1 { margin:6px 0 0; font-size:26px; font-weight:700; }
  .meta { color:var(--muted); font-size:13px; text-align:right; }
  .grid { display:grid; grid-template-columns:repeat(auto-fill,minmax(320px,1fr)); gap:22px; }
  .card { background:var(--card); border:1px solid var(--border); border-radius:14px; overflow:hidden; display:flex; flex-direction:column; }
  .media { position:relative; background:#000; aspect-ratio:9/16; max-height:420px; width:100%; }
  video { width:100%; height:100%; object-fit:contain; background:#000; }
  .badge { position:absolute; top:12px; left:12px; background:rgba(11,13,18,.86); border:1px solid var(--border); padding:4px 10px; border-radius:8px; font-weight:700; font-size:13px; }
  .score { position:absolute; top:12px; right:12px; background:linear-gradient(135deg,var(--accent),var(--violet)); padding:4px 10px; border-radius:8px; font-weight:800; font-size:14px; }
  .body { padding:16px 18px 18px; display:flex; flex-direction:column; gap:10px; flex:1; }
  .title { font-weight:700; font-size:16px; line-height:1.3; }
  .hook { color:#8AB4FF; font-size:13px; font-weight:600; }
  .why { color:var(--muted); font-size:13px; line-height:1.45; }
  .why b { color:var(--accent); text-transform:uppercase; font-size:11px; letter-spacing:1px; margin-right:6px; }
  .caption { background:#0E1119; border:1px solid var(--border); border-radius:8px; padding:10px; font-size:12px; color:#CBD5E1; }
  .actions { display:flex; gap:8px; margin-top:auto; padding-top:6px; }
  button { flex:1; border:none; border-radius:8px; padding:9px 12px; font-weight:600; font-size:13px; cursor:pointer; background:#1E2536; color:var(--text); }
  button.post { background:var(--accent); }
  button.post:disabled { background:#272E40; color:#6D7890; cursor:not-allowed; }
  button.approved { background:var(--green); color:#052011; }
  .timings { margin-top:28px; color:var(--muted); font-size:12px; display:flex; gap:18px; flex-wrap:wrap; border-top:1px solid var(--border); padding-top:16px; }
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div>
      <div class="brand">■ PEAKCUT CLIP REVIEW</div>
""");
        sb.AppendLine($"      <h1>{WebUtility.HtmlEncode(manifest.Title)}</h1>");
        sb.AppendLine("    </div>");
        sb.AppendLine($"    <div class=\"meta\">{manifest.Clips.Count} clip(s) · {manifest.TotalSeconds.ToString("0.0", inv)}s total · {WebUtility.HtmlEncode(manifest.AiProvider)}<br/>Locked until watched</div>");
        sb.AppendLine("  </header>");
        sb.AppendLine("  <div class=\"grid\">");

        foreach (var c in manifest.Clips)
        {
            var relVideo = string.IsNullOrWhiteSpace(c.VideoPath) ? "" : Path.GetRelativePath(jobDir, c.VideoPath).Replace('\\', '/');
            var relThumb = string.IsNullOrWhiteSpace(c.ThumbnailPath) ? "" : Path.GetRelativePath(jobDir, c.ThumbnailPath).Replace('\\', '/');
            sb.AppendLine($"    <div class=\"card\" data-clip=\"{c.Index}\">");
            sb.AppendLine("      <div class=\"media\">");
            sb.AppendLine($"        <video controls preload=\"metadata\" poster=\"{WebUtility.HtmlEncode(relThumb)}\" src=\"{WebUtility.HtmlEncode(relVideo)}\"></video>");
            sb.AppendLine($"        <div class=\"badge\">#{c.Index:00} · {c.Duration.ToString("0", inv)}s · {c.Layout}</div>");
            sb.AppendLine($"        <div class=\"score\">{WebUtility.HtmlEncode(c.FormattedScore)}</div>");
            sb.AppendLine("      </div>");
            sb.AppendLine("      <div class=\"body\">");
            sb.AppendLine($"        <div class=\"title\">{WebUtility.HtmlEncode(c.Title)}</div>");
            sb.AppendLine($"        <div class=\"hook\">Hook: {WebUtility.HtmlEncode(c.Hook)}</div>");
            sb.AppendLine($"        <div class=\"why\"><b>why</b>{WebUtility.HtmlEncode(c.Why)}</div>");
            sb.AppendLine($"        <div class=\"caption\">{WebUtility.HtmlEncode(c.Caption)}<br/><span style=\"color:#7FB0FF\">{WebUtility.HtmlEncode(c.Hashtags)}</span></div>");
            sb.AppendLine("        <div class=\"actions\">");
            sb.AppendLine($"          <button onclick=\"copyCap(this)\" data-cap=\"{WebUtility.HtmlEncode($"{c.Title}\n\n{c.Caption}\n\n{c.Hashtags}".Trim())}\">Copy Post Pack</button>");
            sb.AppendLine("          <button class=\"post\" disabled title=\"Watch at least 70% to unlock\">🔒 Locked</button>");
            sb.AppendLine("        </div>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </div>");
        }

        sb.AppendLine("  </div>");
        sb.AppendLine("  <div class=\"timings\">");
        foreach (var kv in manifest.StageSeconds)
            sb.AppendLine($"    <span><b>{WebUtility.HtmlEncode(kv.Key.ToUpperInvariant())}</b> {kv.Value.ToString("0.0", inv)}s</span>");
        sb.AppendLine("  </div>");
        sb.AppendLine("""
</div>
<script>
document.querySelectorAll('.card').forEach(card => {
  const v = card.querySelector('video');
  const btn = card.querySelector('.post');
  v.addEventListener('timeupdate', () => {
    if (v.duration > 0 && v.currentTime / v.duration >= 0.7 && btn.disabled) {
      btn.disabled = false;
      btn.textContent = '✓ Mark Ready';
    }
  });
  btn.addEventListener('click', () => {
    btn.classList.toggle('approved');
    btn.textContent = btn.classList.contains('approved') ? '✓ Approved' : '✓ Mark Ready';
  });
});
function copyCap(b) {
  navigator.clipboard.writeText(b.dataset.cap || '');
  const old = b.textContent; b.textContent = 'Copied!'; setTimeout(() => b.textContent = old, 1200);
}
</script>
</body>
</html>
""");
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        return path;
    }
}
