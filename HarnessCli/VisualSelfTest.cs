using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Selftests of the visual sync check with made-up samples.</summary>
internal static class VisualSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        Keys();
        Good();
        Faults();
        Gates();
        Images();
        Files();
        return _failures;
    }

    // A room: a lantern with flames, pods, a walking enemy, a looping banner, plus random short particle bursts.
    private static VisualSample Sample(bool host, int n, double sec, Action<List<VisualItem>>? edit = null) {
        var s = new VisualSample { seq = n + 1, t = 1_000_000 + (long) (sec * 1000), scene = "Wisp_02", gameState = "PLAYING", camX = 50, camY = 10, camZ = -38, fov = 24, aspect = 16.0 / 9 };
        VisualItem Item(string key, double x, double y, double z = 0, string sprite = "a", int frame = -1) => new() { key = key, x = x, y = y, z = z, cx = x, cy = y, sprite = sprite, frame = frame };
        s.items.Add(Item("Lantern", 45, 9, sprite: "lantern"));
        s.items.Add(Item("Lantern/flame", 45, 10, sprite: "flame" + (int) (sec * 8 % 5), frame: (int) (sec * 8 % 5)));
        s.items.Add(Item("Pod", 55, 12, sprite: "pod"));
        s.items.Add(Item("Pod", 58, 12, sprite: "pod"));
        s.items.Add(Item(VisualKey.ForEntity(3, "Mossgrub", ""), 48 + 4 * Math.Sin(sec), 6, sprite: "walk" + (int) (sec * 12 % 7)));
        s.items.Add(Item("Banner", 52, 13, sprite: "banner" + (int) (sec * 10 % 9)));
        // random short bursts, different in the two games
        var rnd = new Random((host ? 1000 : 2000) + n);
        for (var k = 0; k < 4; k++) {
            var p = Item("Dust", 35 + rnd.NextDouble() * 30, 2 + rnd.NextDouble() * 16);
            p.kind = "p";
            s.items.Add(p);
        }

        edit?.Invoke(s.items);
        return s;
    }

    private static List<VisualSample> Side(bool host, Action<List<VisualItem>>? edit = null, double offset = 0, double secs = 8, Action<VisualSample>? all = null) {
        var res = new List<VisualSample>();
        for (var n = 0; n * 0.5 < secs; n++) {
            var s = Sample(host, n, n * 0.5 + offset, edit);
            all?.Invoke(s);
            res.Add(s);
        }

        return res;
    }

    private static VisualResult Pair(Action<List<VisualItem>>? clientEdit = null, Action<VisualSample>? clientAll = null, Action<List<VisualItem>>? hostEdit = null) =>
        VisualCompare.Run(Side(true, hostEdit), Side(false, clientEdit, 0.06, all: clientAll), new VisualConfig());

    private static string Show(VisualResult r) => string.Join("; ", r.Findings.Select(f => $"{f.Kind} {f.Key} {f.Seconds:0.0}s"));

    private static void Keys() {
        Check(VisualKey.Normalize("Mossgrub(Clone)/Sprite (1)") == "Mossgrub/Sprite (1)" && VisualKey.ForEntity(3, "Mossgrub", "body(Clone)") == "entity:3:Mossgrub/body", "visual: the client copy and the original get one key");
        var s = new VisualSample { camZ = -38, fov = 24, aspect = 2 };
        VisualView.Half(s, 0, out var w, out var h);
        Check(Math.Abs(h - 8.08) < 0.01 && Math.Abs(w - 16.15) < 0.01 && VisualView.Contains(s, 20, 0, 40, 0) && !VisualView.Contains(s, 20, 0, 0, 0), "visual: the view grows with depth");
    }

    private static void Good() {
        var r = Pair();
        Check(r.Findings.Count == 0 && r.Compared == 16, $"visual: a good pair (0.06 s apart, moving enemy, animations, random particles) gives nothing: {Show(r)}");
    }

    private static void Fault(string what, string kind, string key, Action<List<VisualItem>> edit, Action<List<VisualItem>>? hostEdit = null) {
        var r = Pair(edit, hostEdit: hostEdit);
        Check(r.Findings.Count == 1 && r.Findings[0].Kind == kind && r.Findings[0].Key == key && r.Findings[0].Seconds >= 1.5, $"visual: {what} is reported as {kind}: {Show(r)}");
    }

    private static void Faults() {
        VisualItem At(List<VisualItem> l, string key) => l.First(i => i.key == key);
        Fault("a renderer switched off (lantern without flames)", "missing", "Lantern/flame", l => l.RemoveAll(i => i.key == "Lantern/flame"));
        Fault("an object on the client only", "extra", "Lever", l => l.Add(new VisualItem { key = "Lever", x = 50, y = 9, cx = 50, cy = 9 }));
        Fault("an object moved 3 units (pods on the floor)", "elsewhere", "Pod", l => { var p = At(l, "Pod"); p.y -= 3; p.cy -= 3; });
        Fault("z + 15", "z", "Lantern", l => At(l, "Lantern").z += 15);
        Fault("alpha 0.3", "alpha", "Lantern", l => At(l, "Lantern").a = 0.3);
        Fault("a frozen animation", "frozen", "Banner", l => At(l, "Banner").sprite = "banner0");
        Fault("a frozen animation on the host", "frozen", "Banner", _ => { }, l => At(l, "Banner").sprite = "banner0");
        Fault("another still picture", "sprite", "Lantern", l => At(l, "Lantern").sprite = "broken");
        Fault("a lasting particle system on one side only", "particles-missing", "Smoke", _ => { }, l => l.Add(new VisualItem { key = "Smoke", kind = "p", x = 50, y = 8, cx = 50, cy = 8 }));
        var frames = Pair(l => { var f = At(l, "Lantern"); f.clip = "idle"; f.sprite = "idle3"; f.frame = 3; }, hostEdit: l => { var f = At(l, "Lantern"); f.clip = "idle"; f.sprite = "idle1"; f.frame = 1; });
        Check(frames.Findings.Count == 0, "visual: one clip caught at different frames is no difference: " + Show(frames));
        var r = Pair(l => l.RemoveAll(i => i.key == "Pod" || i.key == "Lantern"), s => { if (s.seq > 2) s.camX = 75; });
        Check(r.Findings.Count == 0, "visual: what is outside the other game's view is not compared: " + Show(r));
        r = Pair(clientAll: s => s.camX = 53);
        Check(r.Findings.Count == 0 && r.ImageCompared == 0, "visual: a different camera position alone is no difference: " + Show(r));
        // only samples 5..7 (1 s) lack the flame
        r = Pair(clientAll: s => { if (s.seq is >= 6 and <= 8) s.items.RemoveAll(i => i.key == "Lantern/flame"); });
        Check(r.Findings.Count == 0 && r.ShortDifferences == 1, "visual: a difference of 1 s is counted but not reported: " + Show(r));
        r = Pair(l => l.RemoveAll(i => i.key == "Lantern/flame"), s => s.capped = true);
        Check(r.Findings.Count == 0 && r.CappedPairs > 0, "visual: a capped list proves no absence, and the report says it was capped");
        var cfg = new VisualConfig();
        var bad = VisualCompare.Run(Side(true), Side(false, l => At(l, "Lantern").a = 0.3, 0.06), cfg);
        var real = VisualCompare.Run(Side(true), Side(false, l => { At(l, "Lantern").a = 0.3; l.RemoveAll(i => i.key == "Lantern/flame"); }, 0.06), cfg);
        VisualCompare.ApplyBaseline(real, bad, "rest", cfg);
        Check(real.Findings.Count == 1 && real.Findings[0].Kind == "missing" && real.Ignored.Count == 1 && real.Ignored[0].Ignored!.Contains("rest"), "visual: what the baseline also has goes to the listed ignored section");
    }

    private static void Gates() {
        void Skips(string what, Action<VisualSample> client, string reason) {
            var r = Pair(l => l.RemoveAll(i => i.key == "Pod"), client);
            Check(r.Findings.Count == 0 && r.Compared == 0 && r.Skipped.Keys.Any(k => k.Contains(reason)), $"visual: {what} is not compared");
        }

        Skips("a different scene", s => s.scene = "Belltown_08", "different scenes");
        Skips("a paused game", s => s.gameState = "PAUSED", "not in play");
        Skips("a fade", s => s.fade = 0.8, "fade");
        Skips("a hero without control", s => s.heroControl = false, "controllable");
        Skips("samples too far apart", s => s.t += 100_000, "within");
    }

    private static byte[] Picture(Func<int, int, byte> f) {
        var p = new byte[VisualCompare.ImgW * VisualCompare.ImgH * 3];
        for (var y = 0; y < VisualCompare.ImgH; y++)
            for (var x = 0; x < VisualCompare.ImgW; x++) {
                var o = (y * VisualCompare.ImgW + x) * 3;
                p[o] = p[o + 1] = p[o + 2] = f(x, y);
            }

        return p;
    }

    private static Action<VisualSample> Image(Func<int, int, byte> f) {
        var packed = Convert.ToBase64String(VisualCompare.Pack(Picture(f)));
        return s => { s.img = packed; s.imgW = VisualCompare.ImgW; s.imgH = VisualCompare.ImgH; };
    }

    private static void Images() {
        var plain = Image((x, _) => (byte) (x / 2));
        // a bright 30x30 block in the top left corner (rows are bottom-up)
        var block = Image((x, y) => x < 30 && y >= 150 ? (byte) 250 : (byte) (x / 2));
        VisualResult Cmp(Action<VisualSample> client, double camDx = 0, Action<VisualSample>? both = null) => VisualCompare.Run(
            Side(true, all: s => { plain(s); both?.Invoke(s); }), Side(false, offset: 0.06, all: s => { client(s); s.camX += camDx; both?.Invoke(s); }), new VisualConfig());
        var r = Cmp(plain);
        Check(r.Findings.Count == 0 && r.ImageCompared == 16, "visual: equal images give nothing");
        r = Cmp(block);
        Check(r.Findings is [{ Kind: "tiles" }] && r.Findings[0].Tiles.Count == 4 && r.Findings[0].Detail.Contains("0,0"), "visual: a changed block is one tile finding: " + Show(r));
        r = Cmp(block, camDx: 2);
        Check(r.Findings.Count == 0 && r.ImageCompared == 0, "visual: images from different camera positions are not compared");
        // view half size at z=0: 14.37 x 8.08; a hero in the top left corner hides the block
        r = Cmp(block, both: s => s.heroes.Add(new VisualHero { x = 50 - 13, y = 10 + 7 }));
        Check(r.Findings.Count == 0, "visual: tiles around a hero are left out: " + Show(r));
    }

    private static void Files() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-visual-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var plain = Image((x, _) => (byte) (x / 2));
            VisualCheck.WriteSamples(Path.Combine(dir, "host.jsonl"), Side(true, all: plain));
            VisualCheck.WriteSamples(Path.Combine(dir, "client.jsonl"), Side(false, l => l.RemoveAll(i => i.key == "Lantern/flame"), 0.06, all: plain));
            var rc = VisualCheck.Command(new Args(["--replay", dir])).GetAwaiter().GetResult();
            var md = File.ReadAllText(Path.Combine(dir, "summary.md"));
            var png = Directory.GetFiles(Path.Combine(dir, "pairs"), "*.png");
            Check(rc == 0 && md.Contains("Lantern/flame") && md.Contains("## Ignored") && File.Exists(Path.Combine(dir, "summary.json")) && png.Length == 1 && File.ReadAllBytes(png[0])[1] == 'P',
                "visual: --replay reads recordings and writes the summary and one picture pair");
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
