using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitVr.Core.Gltf;
using RevitVr.Core.Progress;
using RevitVr.Core.Scene;

namespace RevitVr.Addin.Export;

public static class Paths
{
    public static string AddinDir => Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;

    public static string ExportDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitVR", "export");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Walks up from the add-in looking for the web app (homepage + viewer).</summary>
    public static string? FindVrWeb()
    {
        foreach (var name in new[] { "VRHUB_WEB", "REVITVR_WEB" })
        {
            var env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "index.html"))) return env;
        }

        // Installed: <addin folder>\web. Repository: <repo>\web a few levels up. "vr-web" is what the
        // folder was called before the monorepo, and old installs still have that name.
        var dir = new DirectoryInfo(AddinDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            foreach (var name in new[] { "web", "vr-web" })
            {
                var candidate = Path.Combine(dir.FullName, name);
                if (File.Exists(Path.Combine(candidate, "index.html"))) return candidate;
            }
        }
        return null;
    }

    /// <summary>Finds the server executable, preferring the packaged copy.</summary>
    public static string? FindServer()
    {
        foreach (var name in new[] { "VRHUB_SERVER", "REVITVR_SERVER" })
        {
            var env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        }

        var packaged = Path.Combine(AddinDir, "server", "RevitVr.Server.exe");
        if (File.Exists(packaged)) return packaged;

        var dir = new DirectoryInfo(AddinDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                foreach (var tfm in new[] { "net9.0", "net10.0", "net8.0" })
                {
                    var p = Path.Combine(dir.FullName, "server", "RevitVr.Server", "bin", cfg, tfm,
                                         "RevitVr.Server.exe");
                    if (File.Exists(p)) return p;
                }
            }
        }
        return null;
    }

    public static int FreePort(int start = 8765, int end = 8795)
    {
        for (var p = start; p <= end; p++)
            if (!Launch.Adb.PortOpen(p, 120)) return p;
        return start;
    }
}

public sealed record ExportOutcome(
    bool Ok,
    string ScenePath,
    string Message,
    int Triangles,
    int Materials,
    int Segments,
    int Openings,
    long GlbBytes,
    string Slug = "");

public static class ExportJob
{
    /// <summary>
    /// Above this, the export dialog suggests cropping. Measured on a Quest 3: a 3.4 M-triangle
    /// building (155 MB GLB) runs acceptably, so this sits well past a normal project rather than
    /// nagging about one.
    /// </summary>
    private const int HeavySceneTriangles = 6_000_000;

    public static ExportOutcome Run(Document doc, View view, IExportProgress? progress = null)
    {
        var p = progress ?? NullExportProgress.Instance;
        var sw = Stopwatch.StartNew();
        var dir = Paths.ExportDir;
        var glbPath = Path.Combine(dir, "scene.glb");
        var jsonPath = Path.Combine(dir, "colliders.json");

        // Baked occlusion subdivides large triangles and shades per vertex, so it changes the mesh.
        // It is off by default: the honest baseline is the model as Revit exports it, and it can be
        // switched on in settings.ini once the geometry itself looks right.
        var settings = ExportSettings.Load();

        // How the bar is divided. The element walk is most of a normal export; the bake is only
        // given room when it actually runs — a switched-off stage would otherwise leave the bar
        // sitting still for the whole collider pass, which reads as a hang.
        double at = 0;
        var geometryBand = settings.BakeOcclusion ? 0.58 : 0.84;
        var geometryTrack = new StageProgress(p, "reading geometry", at, geometryBand);
        at = geometryBand;

        StageProgress? bakeTrack = null;
        if (settings.BakeOcclusion)
        {
            bakeTrack = new StageProgress(p, "baking occlusion", at, at + 0.22);
            at += 0.22;
        }

        var sceneBand = at + 0.04;
        var sceneTrack = new StageProgress(p, "building the scene", at, sceneBand);
        at = sceneBand;

        var colliderBand = at + 0.08;
        var colliderTrack = new StageProgress(p, "building colliders", at, colliderBand);
        at = colliderBand;

        var publishTrack = new StageProgress(p, "publishing to the library", at, 1.0);

        p.Report("reading geometry", 0, doc.Title);

        // ---- render geometry -------------------------------------------------
        // A direct model walk rather than CustomExporter: only this way do family instances keep
        // their placement, which is what doors, windows, mullions and furniture all are.
        var builder = new GltfBuilder();
        var harvest = new GeometryExporter(doc, builder);
        harvest.Export(view, geometryTrack);

        AoReport? ao = null;
        if (settings.BakeOcclusion)
        {
            var tris = builder.TriangleCount;
            var aoOptions = new AoOptions
            {
                Rays = tris > 750_000 ? 16 : tris > 300_000 ? 24 : settings.Rays,
                MaxEdge = tris > 1_000_000 ? 0f : tris > 300_000 ? 1.0f : settings.SubdivisionMetres,
            };

            // The bake is pure computation over the assembled soup — every Revit call is already
            // done — and it saturates every core. On a worker, this thread stays free to pump the
            // bar, which is what makes per-vertex progress possible at all.
            ao = progress is IExportProgressHost host
                ? host.RunDetached(() => builder.BakeVertexOcclusion(aoOptions, bakeTrack))
                : builder.BakeVertexOcclusion(aoOptions, bakeTrack);
        }

        sceneTrack.Report(0.1, "assembling the GLB");
        var glb = builder.Build(sceneTrack);
        sceneTrack.Report(0.85, $"{glb.Length / 1048576.0:0.0} MB");
        File.WriteAllBytes(glbPath, glb);
        sceneTrack.Report(1.0, "scene.glb written");

        // ---- manifest + collision -------------------------------------------
        var manifest = new SceneManifest
        {
            Name = doc.Title,
            RevitVersion = int.TryParse(doc.Application.VersionNumber, out var v) ? v : 0,
            TriangleCount = builder.TriangleCount,
            EyeHeight = 1.6f,
        };

        SetSpawnFromView(view, manifest);
        var stats = ColliderExtractor.Build(doc, view, manifest, colliderTrack);
        ApplySpawnSanity(manifest);
        File.WriteAllText(jsonPath, manifest.ToJson());

        // Per-railing detail beside the scene, so a railing that misbehaves in the headset can be
        // traced to an ElementId instead of guessed at from coordinates.
        File.WriteAllText(
            Path.Combine(dir, "railings.json"),
            System.Text.Json.JsonSerializer.Serialize(stats.Railings, SceneManifest.JsonOptions));

        // Per-material texture scale beside the scene: the raw value Revit gave, the unit it
        // claimed, and the tile size that went into the GLB. A texture that is out of scale is
        // almost always a unit that was read wrong, and this is what shows it.
        File.WriteAllText(
            Path.Combine(dir, "textures.json"),
            System.Text.Json.JsonSerializer.Serialize(harvest.Textures.Rows, SceneManifest.JsonOptions));

        sw.Stop();

        var message =
            $"Exported in {sw.Elapsed.TotalSeconds:0.0}s — {builder.TriangleCount:N0} tris, " +
            $"{builder.MaterialCount} materials, {stats.WallRuns} wall runs → {manifest.Segments.Count} colliders, " +
            $"{stats.Openings} door openings cut, {stats.RailingBoxes} railing colliders.\n" +
            $"textures: {builder.TextureCount} embedded ({builder.TextureBytes / 1048576.0:0.0} MB), " +
            $"{builder.TexturedMaterials} of {builder.MaterialCount} materials textured.\n" +
            (ao is null
                ? "ambient occlusion: off (settings.ini) — geometry exported as Revit produced it.\n"
                : $"ambient occlusion: {ao.Vertices:N0} vertices, {ao.Rays} rays, " +
                  $"{ao.TrianglesBefore:N0} → {ao.TrianglesAfter:N0} tris, {ao.Seconds:0.0}s.\n") +
            $"{harvest.Elements:N0} elements, {harvest.Instances:N0} instances, {harvest.Solids:N0} solids." +
            (harvest.LightSourcesSkipped > 0
                ? $"\n{harvest.LightSourcesSkipped} light-source meshes skipped."
                : "");

        // A material whose image could not be found silently renders as flat colour, which looks
        // like the texture feature did nothing at all — so name the files.
        if (harvest.Textures.MaterialsMissingImage > 0)
        {
            var shown = harvest.Textures.Warnings.Take(4).ToList();
            message += $"\n\nWARNING: {harvest.Textures.MaterialsMissingImage} texture files could not be found " +
                       "or decoded, so those materials export as flat colour:\n  " +
                       string.Join("\n  ", shown) +
                       (harvest.Textures.Warnings.Count > shown.Count
                           ? $"\n  ...and {harvest.Textures.Warnings.Count - shown.Count} more (see log)"
                           : "");
        }

        // An out-of-scale texture is almost always a unit read the wrong way, so say what came out
        // rather than leaving it to be noticed in the headset.
        var scales = harvest.Textures.Rows.Where(r => !r.ScaleClamped).Select(r => r.TileX)
                          .OrderBy(v => v).ToList();
        var clampedCount = harvest.Textures.Rows.Count(r => r.ScaleClamped);

        if (scales.Count > 0)
        {
            message += $"\ntexture scale: median {scales[scales.Count / 2]:0.##} m per repeat " +
                       $"(range {scales[0]:0.##}–{scales[^1]:0.##} m), full detail in textures.json.";
        }

        if (clampedCount > 0)
        {
            message += $"\n\nWARNING: {clampedCount} texture sizes were outside anything a texture could be " +
                       $"({TextureScale.MinMetres:0.##}–{TextureScale.MaxMetres:0} m per repeat) and were " +
                       "replaced with 1 m. This is a unit problem, not a big pattern — textures.json " +
                       "has the raw value and the unit Revit reported for each material.";
        }

        // A zero here is the difference between "walkthrough" and "sealed box", so say it loudly.
        if (stats.DoorsFound > 0 && stats.Openings == 0)
            message += $"\n\nWARNING: {stats.DoorsFound} doors found, none matched a wall. " +
                       "Doorways will be solid — send the log at " + App.LogPath;

        if (stats.RailingsUnplaced > 0)
            message += $"\n\nWARNING: {stats.RailingsUnplaced} railings have no collider: their geometry " +
                       "could not be read and their extent spans more than one storey. railings.json " +
                       "lists them by ElementId — send it, with the log at " + App.LogPath;

        // 3.4 M triangles and a 155 MB GLB were measured running acceptably on a Quest 3, so the
        // note is for scenes well past that rather than for a normal building.
        if (builder.TriangleCount > HeavySceneTriangles)
            message += $"\n\nNote: {builder.TriangleCount / 1_000_000.0:0.0} M triangles, " +
                       $"{glb.Length / (1024 * 1024)} MB — a large scene for a standalone headset. " +
                       "If the frame rate suffers, cropping the 3D view to one floor helps, and " +
                       "makes the baked occlusion sharper too.";

        var outcome = new ExportOutcome(
            true, dir, message,
            builder.TriangleCount, builder.MaterialCount, manifest.Segments.Count, stats.Openings, glb.Length);

        if (builder.TriangleCount == 0)
        {
            p.Report("done", 1.0, "nothing to export");
            return outcome with { Ok = false, Message = "Nothing exported. Is the view empty or cropped out?" };
        }

        // Publish into the shared library the homepage lists. Keyed by the document's file name,
        // so this export replaces the previous card for the same project rather than adding one.
        // A failure here must not fail the export: the scene is written and walkable either way.
        try
        {
            var slug = ModelLibrary.Publish(
                dir,
                doc.Title,
                string.IsNullOrWhiteSpace(doc.PathName) ? null : doc.PathName,
                view.Name,
                builder.TriangleCount,
                int.TryParse(doc.Application.VersionNumber, out var rv) ? rv : 0,
                publishTrack);

            outcome = outcome with
            {
                Slug = slug,
                Message = outcome.Message + $"\nLibrary: {slug} — in the model list.",
            };
        }
        catch (Exception ex)
        {
            App.Log("library publish failed: " + ex);
            outcome = outcome with
            {
                Message = outcome.Message + "\nWARNING: could not add this export to the model library: " + ex.Message,
            };
        }

        p.Report("done", 1.0, $"{builder.TriangleCount:N0} triangles");
        return outcome;
    }

    private static void SetSpawnFromView(View view, SceneManifest manifest)
    {
        const double ft = GeometryExporter.FeetToMetres;

        if (view is View3D v3d)
        {
            try
            {
                var o = v3d.GetOrientation();
                var eye = o.EyePosition;
                var fwd = o.ForwardDirection;
                manifest.Spawn = new[] { (float)(eye.X * ft), (float)(eye.Z * ft), (float)(-eye.Y * ft) };
                manifest.SpawnForward = new[] { (float)fwd.X, (float)fwd.Z, (float)(-fwd.Y) };
                return;
            }
            catch
            {
                // section boxes and some iso views have no orientation; fall through to the crop box
            }

            var box = v3d.GetSectionBox();
            if (box is not null)
            {
                var c = box.Transform.OfPoint((box.Min + box.Max) * 0.5);
                manifest.Spawn = new[] { (float)(c.X * ft), (float)(c.Z * ft), (float)(-c.Y * ft) };
                manifest.SpawnForward = new[] { 0f, 0f, -1f };
                return;
            }
        }

        var bb = view.get_BoundingBox(null);
        var mid = bb is null ? XYZ.Zero : (bb.Min + bb.Max) * 0.5;
        manifest.Spawn = new[] { (float)(mid.X * ft), (float)(mid.Z * ft), (float)(-mid.Y * ft) };
        manifest.SpawnForward = new[] { 0f, 0f, -1f };
    }

    /// <summary>
    /// A 3D view's camera is often nowhere near the building — axonometric views report a
    /// synthetic eye position well outside the model, which would drop the player in the void.
    /// If the spawn isn't standing on a floor slab, move it to the middle of the largest one.
    /// </summary>
    private static void ApplySpawnSanity(SceneManifest manifest)
    {
        var surfaces = manifest.Surfaces;
        if (surfaces.Count == 0) return;

        var x = manifest.Spawn[0];
        var y = manifest.Spawn[1];
        var z = manifest.Spawn[2];

        var standing = surfaces.Any(s =>
            s.Contains(x, z) &&
            y >= s.Y - 0.5f && y <= s.Y + 3.5f);
        if (standing) return;

        var lowest = surfaces.Min(s => s.Y);
        var ground = surfaces
            .Where(s => Math.Abs(s.Y - lowest) < 0.3f)
            .OrderByDescending(s => s.Area)
            .First();

        var (spawnX, spawnZ) = PointOn(ground);
        manifest.Spawn = new[] { spawnX, ground.Y + manifest.EyeHeight, spawnZ };
        manifest.SpawnForward = new[] { 0f, 0f, -1f };
        manifest.Warnings.Add("View camera was outside the model; spawn moved to the largest ground-floor slab.");
    }

    /// <summary>
    /// A point you can actually stand on within a surface.
    ///
    /// The middle of a floor slab is not on the floor when the slab is a ring around a stairwell:
    /// the bounding-box centre falls into the opening, and spawning there drops the player down
    /// the stair. So ask the surface itself, widening a grid of interior points until one lands on
    /// it, and fall back to the centre only when nothing does.
    /// </summary>
    private static (float X, float Z) PointOn(WalkSurface surface)
    {
        var cx = (surface.MinX + surface.MaxX) / 2f;
        var cz = (surface.MinZ + surface.MaxZ) / 2f;
        if (surface.Contains(cx, cz)) return (cx, cz);

        var width = surface.MaxX - surface.MinX;
        var depth = surface.MaxZ - surface.MinZ;

        for (var steps = 8; steps <= 128; steps *= 2)
        {
            for (var i = 0; i < steps; i++)
            {
                for (var j = 0; j < steps; j++)
                {
                    var x = surface.MinX + width * (i + 0.5f) / steps;
                    var z = surface.MinZ + depth * (j + 0.5f) / steps;
                    if (surface.Contains(x, z)) return (x, z);
                }
            }
        }

        return (cx, cz);
    }

    /// <summary>Starts the static server if it isn't already listening. Returns the port.</summary>
    public static int EnsureServer(bool lan, out string? error)
    {
        error = null;

        // reuse a server that's already up and speaking the transport we need
        var status = ProbeStatus(lan, out var runningPort);
        if (status is not null) return runningPort;

        var serverExe = Paths.FindServer();
        var web = Paths.FindVrWeb();
        if (serverExe is null) { error = "RevitVr.Server.exe not found (build it, or set REVITVR_SERVER)."; return 0; }
        if (web is null) { error = "web app folder not found (set VRHUB_WEB)."; return 0; }

        var port = Paths.FreePort();
        try
        {
            var psi = new ProcessStartInfo(serverExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--app"); psi.ArgumentList.Add(web);
            psi.ArgumentList.Add("--scene"); psi.ArgumentList.Add(Paths.ExportDir);
            psi.ArgumentList.Add("--library"); psi.ArgumentList.Add(ModelLibrary.Root);
            psi.ArgumentList.Add("--port"); psi.ArgumentList.Add(port.ToString());
            // no --lan: the server always listens on both http (loopback) and https (LAN).
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            error = "Could not start server: " + ex.Message;
            return 0;
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (Launch.Adb.PortOpen(port, 200)) return port;
            Thread.Sleep(200);
        }

        error = "Server did not come up on port " + port;
        return 0;
    }

    /// <summary>Addresses the headset might reach us on, best candidate first.</summary>
    public static IReadOnlyList<string> LanAddresses()
        => RevitVr.Core.NetAddress.Ranked().Select(c => c.Address.ToString()).ToList();

    public static string LanAddress() => LanAddresses().FirstOrDefault() ?? "127.0.0.1";

    private static object? ProbeStatus(bool lan, out int port)
    {
        port = 0;
        var want = lan ? "https" : "http";
        for (var p = 8765; p <= 8795; p++)
        {
            if (!Launch.Adb.PortOpen(p, 80)) continue;
            try
            {
                var scheme = p == 8765 && lan ? "https" : "http";
                // a lan server answers on https; probe both cheaply
                foreach (var s in new[] { "http", "https" })
                {
                    try
                    {
                        using var http = CreateClient();
                        var json = http.GetStringAsync($"{s}://127.0.0.1:{p}/api/status").GetAwaiter().GetResult();
                        using var d = JsonDocument.Parse(json);
                        if (!d.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean()) continue;
                        // A server from before the library existed answers here too, but its "/" is a
                        // single scene and not the model list. Reusing it would open the wrong page.
                        if (!d.RootElement.TryGetProperty("library", out var lib) ||
                            lib.ValueKind != JsonValueKind.String) continue;
                        // The headset on Wi-Fi needs the https listener; adb needs only the http one.
                        if (want == "https" &&
                            !(d.RootElement.TryGetProperty("https", out var h) &&
                              h.ValueKind == JsonValueKind.True)) continue;
                        port = p;
                        return d.RootElement.Clone();
                    }
                    catch { }
                }
            }
            catch { /* not ours */ }
        }
        return null;
    }

    private static System.Net.Http.HttpClient CreateClient()
    {
        var handler = new System.Net.Http.HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        return new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(700) };
    }
}
