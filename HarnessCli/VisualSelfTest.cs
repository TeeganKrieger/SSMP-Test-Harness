using System.Text.Json;
using System.Text.Json.Nodes;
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
        Noise();
        Levels();
        Accepted();
        ImportanceMap();
        RoomSettings();
        Explanations();
        OwnChanges();
        Joined();
        OneSided();
        NoInput();
        Timing();
        Coverage();
        CamerasApart();
        ShortThings();
        Activations();
        Files();
        Three();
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
        Skips("a hero the game has taken control of", s => { s.heroControl = false; s.held = true; }, "control");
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

    // Each rule against false reports, both ways: the noise is gone, the real fault is still found.
    private static void Noise() {
        var cfg = new VisualConfig();
        VisualResult Cmp(Action<VisualSample> host, Action<VisualSample> client, double secs = 30) =>
            VisualCompare.Run(Side(true, secs: secs, all: host), Side(false, offset: 0.06, secs: secs, all: client), cfg);
        static double Sec(VisualSample s) => (s.seq - 1) * 0.5;

        // an idle animation that rests up to 3 s on a picture, at different moments in the two games
        static Action<VisualSample> Idle(double shift, Func<double, bool>? stopped = null) => s => {
            var at = Sec(s) + shift;
            var i = s.items.First(i => i.key == "Lantern");
            i.clip = "Idle";
            // pictures: 3 s rest, then a change every half second
            var step = stopped?.Invoke(Sec(s)) == true ? 99 : at % 5 < 3 ? 0 : 1 + (int) ((at % 5 - 3) * 2);
            i.sprite = "idle" + step;
            i.frame = step;
        };
        var r = Cmp(Idle(0), Idle(2.5));
        Check(r.Findings.Count == 0, "visual: an idle animation with long rests is not frozen: " + Show(r));
        r = Cmp(Idle(0), Idle(2.5, t => t is >= 10 and < 20));
        Check(r.Findings is [{ Kind: "frozen" }] && r.Findings[0].Detail.Contains("on the client"), "visual: an animator stopped for 10 s is still found: " + Show(r));
        r = Cmp(Idle(0), Idle(2.5, _ => true));
        Check(r.Findings is [{ Kind: "frozen", Whole: true }], "visual: something that never moves on the client is frozen for the whole recording: " + Show(r));

        // water in the bottom row: the same waves, out of phase
        static Action<VisualSample> Water(double shift, int level = 0, Func<double, bool>? broken = null) => s => {
            var phase = (Sec(s) + shift) * 2;
            var bad = broken?.Invoke(Sec(s)) == true;
            var p = Picture((x, y) => y >= 20 ? (byte) 60 : (byte) ((bad ? 0 : level) + ((x / 20 + (int) phase) % 2 == 0 ? 80 : 140)));
            s.img = Convert.ToBase64String(VisualCompare.Pack(p));
            s.imgW = VisualCompare.ImgW;
            s.imgH = VisualCompare.ImgH;
        };
        r = Cmp(Water(0), Water(0.5));
        Check(r.Findings.Count == 0 && r.ImageCompared > 40, "visual: moving water out of phase is no tile difference: " + Show(r));
        r = Cmp(Water(0), Water(0.5, 60));
        Check(r.Findings is [{ Kind: "tiles", Whole: true }] && r.Findings[0].Tiles.Count == 16, "visual: a tile that is always different is found although it moves: " + Show(r));
        var still = Image((x, y) => (byte) 60);
        var block = Image((x, y) => x < 40 && y < 20 ? (byte) 200 : (byte) 60);
        r = Cmp(still, s => { if (Sec(s) is >= 10 and < 13) block(s); else still(s); });
        Check(r.Findings is [{ Kind: "tiles" }] && r.Findings[0].Tiles.Count == 2, "visual: 3 s of a changed tile on a still background is found: " + Show(r));

        // the client shows everything 0.3 s after the host
        VisualResult Behind(double lag, Func<double, Action<VisualSample>> show) {
            static double Sec2(VisualSample s) => (s.t - 1_000_000) / 1000.0;
            return VisualCompare.Run(Side(true, secs: 30, all: s => show(Sec2(s))(s)), Side(false, offset: 0.35, secs: 30, all: s => show(Sec2(s) - 0.35)(s)),
                new VisualConfig { LagSec = lag, DurationSec = 0 });
        }
        Action<VisualSample> Appears(double at) => at is >= 10 and < 13 or >= 20 and < 23 ? block : still;
        r = Behind(0.4, Appears);
        Check(!r.Findings.Any(f => f.Kind == "tiles"), "visual: a picture the host showed a moment before is latency: " + Show(r));
        Check(Behind(0, Appears).Findings.Any(f => f.Kind == "tiles"), "visual: without the latency window the same is a difference");
        static Action<VisualSample> Hops(double at) => s => s.items.First(i => i.key.StartsWith("entity:", StringComparison.Ordinal)).x = Math.Floor(at * 2 + 0.01) % 2 == 0 ? 45 : 50;
        r = Behind(0.4, Hops);
        Check(!r.Findings.Any(f => f.Key.StartsWith("entity:", StringComparison.Ordinal)), "visual: a thing where the host's was a moment before is latency: " + Show(r));
        Check(Behind(0, Hops).Findings.Any(f => f.Kind == "elsewhere" && f.Key.StartsWith("entity:", StringComparison.Ordinal)), "visual: without the latency window the hopping thing is elsewhere");

        // blades under the host's hands, on their own on the client
        static Action<VisualSample> Blades(string left, string right, double aside = 0) => s => {
            var sec = (s.t - 1_000_000) / 1000.0;
            foreach (var (key, x) in new[] { (left, 44.0), (right, 56.0 + aside) })
                s.items.Add(new VisualItem { key = key, sprite = "blade", x = x + Math.Sin(sec), y = 9, cx = x + Math.Sin(sec), cy = 9 });
        };
        r = Cmp(Blades("Hand L/Blade", "Hand R/Blade"), Blades("Blade", "Blade"));
        Check(r.Findings.Count == 0, "visual: the same things under a parent in one game are the same things: " + Show(r));
        r = Cmp(Blades("Hand L/Blade", "Hand R/Blade"), Blades("Blade", "Blade", aside: -25));
        Check(r.Findings.Count > 0, "visual: a name alone does not pair what is at other places");

        // client camera 2 units to the right
        static Action<VisualSample> Follow(double dx, double extra = 0, string key = "Ocean/layer") => s => {
            s.camX += dx;
            s.items.Add(new VisualItem { key = key, x = 50 + dx + extra, y = 7, cx = 50 + dx + extra, cy = 7 });
        };
        r = Cmp(Follow(0), Follow(2));
        Check(r.Findings.Count == 0, "visual: what follows the camera is not elsewhere: " + Show(r));
        r = Cmp(Follow(0), Follow(2, 3));
        Check(r.Findings is [{ Kind: "elsewhere", Key: "Ocean/layer" }], "visual: an offset other than the camera's is still found: " + Show(r));
        r = Cmp(Follow(0, key: "_GameCameras/Mask"), Follow(2, 3, "_GameCameras/Mask"));
        Check(r.Findings.Count == 0, "visual: the camera rig is left out: " + Show(r));

        // a board of 4 parts on the client only, and one more object elsewhere in the room
        static void Board(VisualSample s) {
            void Add(string key, double x, double y) => s.items.Add(new VisualItem { key = key, x = x, y = y, cx = x, cy = y });
            Add("town/post/Board/Left/Badge", 44, 12);
            Add("town/post/Board/Left/Badge/Text", 44, 12);
            Add("town/post/Board/Right/Badge", 46, 12);
            Add("town/post/Board/Plink", 45, 13);
            Add("town/well/Rope", 60, 5);
        }
        r = Cmp(_ => { }, Board);
        VisualCompare.Group(r.Findings, cfg);
        var g = r.Findings.FirstOrDefault(f => f.Count > 1);
        Check(r.Findings.Count == 2 && g is { Count: 4, Key: "town/post/Board", Kind: "extra", Whole: true } && g.Detail.Contains("Right/Badge") && g.Detail.Contains("Left/Badge/Text"),
            "visual: neighbours under one parent are one finding naming all, the far one stays: " + Show(r));
        r = Cmp(_ => { }, s => { Board(s); if (Sec(s) < 10) s.items.RemoveAll(i => i.key == "town/post/Board/Plink"); });
        VisualCompare.Group(r.Findings, cfg);
        Check(r.Findings.Any(f => f.Key == "town/post/Board/Plink" && f.Count == 0 && !f.Whole), "visual: what starts at another time is a finding of its own: " + Show(r));
    }

    private static void Levels() {
        var cfg = new VisualConfig();
        // the same fault on the same object, once marked as scenery
        VisualResult With(string? role, Action<VisualItem> fault, string key = "Lantern") =>
            Pair(l => { var i = l.First(i => i.key == key); i.role = role; fault(i); }, hostEdit: l => l.First(i => i.key == key).role = role);
        void Both(string what, Action<VisualItem> fault, bool scenery) {
            var strict = With(null, fault);
            var lax = With("scenery", fault);
            Check(strict.Findings is [{ Scenery: false }] && (scenery ? lax.Findings is [{ Scenery: true }] : lax.Findings.Count == 0),
                $"visual: {what}: reported for gameplay, {(scenery ? "also" : "not")} for scenery: {Show(strict)} / {Show(lax)}");
        }

        Both("alpha 0.3", i => i.a = 0.3, false);
        Both("another still picture", i => i.sprite = "broken", false);
        Both("flipped", i => i.sx = -1, false);
        Both("1.5 units aside", i => { i.x += 1.5; i.cx += 1.5; }, false);
        Both("3 units aside", i => { i.x += 3; i.cx += 3; }, true);
        Both("z + 15", i => i.z += 15, true);
        Both("0.7 units too high (water height)", i => { i.y += 0.7; i.cy += 0.7; }, true);
        Check(With(null, i => i.y += 0.3).Findings.Count == 0, "visual: a height difference of 0.3 is within the delay");
        // a sea that rises and falls by one unit: in step (0.06 s apart) nothing, 0.7 too high reported in one piece
        VisualResult Sea(double raise) {
            Action<VisualSample> Add(double up) => s => {
                var y = 3 + up + 0.5 * Math.Sin((s.t - 1_000_000) / 1000.0 * 1.5);
                s.items.Add(new VisualItem { key = "Sea", x = 50, y = y, cx = 50, cy = y });
            };
            return VisualCompare.Run(Side(true, secs: 30, all: Add(0)), Side(false, offset: 0.06, secs: 30, all: Add(raise)), cfg);
        }

        var sea = Sea(0);
        var high = Sea(0.7);
        Check(sea.Findings.Count == 0 && high.Findings is [{ Kind: "elsewhere", Key: "Sea", Whole: true }], "visual: a moving sea in step is fine, 0.7 too high is reported: " + Show(high));
        var r = Pair(l => l.RemoveAll(i => i.key == "Lantern"), hostEdit: l => l.First(i => i.key == "Lantern").role = "scenery");
        Check(r.Findings is [{ Kind: "missing", Scenery: true }], "visual: missing scenery is reported in its own level: " + Show(r));
        var id = VisualKey.ForEntity(3, "Mossgrub", "");
        Check(!VisualCompare.IsScenery(new VisualItem { key = id, role = "scenery" }), "visual: a synced entity is always gameplay");

        // a scenery animation stops for 3 s (not reported) or for good (reported)
        VisualResult Stop(string? role, double from, double to) {
            var a = Side(true, secs: 30, all: s => s.items.First(i => i.key == "Banner").role = role);
            var b = Side(false, offset: 0.06, secs: 30, all: s => {
                var i = s.items.First(i => i.key == "Banner");
                i.role = role;
                if ((s.seq - 1) * 0.5 >= from && (s.seq - 1) * 0.5 < to) i.sprite = "banner0";
            });
            return VisualCompare.Run(a, b, cfg);
        }

        r = Stop("scenery", 10, 13.5);
        Check(r.Findings.Count == 0 && Stop(null, 10, 13.5).Findings is [{ Kind: "frozen" }], "visual: a 3 s standstill counts for gameplay only: " + Show(r));
        r = Stop("scenery", 10, 99);
        Check(r.Findings is [{ Kind: "frozen", Scenery: true }], "visual: scenery that stands for good is reported: " + Show(r));
    }

    private static void Accepted() {
        // the shipped list
        var list = VisualCheck.ReadAccepted(null);
        const string badge = "town/post/Quest_Board Bay Variant/wishwall/Sign Left/Quest Badge (3)";
        static VisualFinding F(string kind, string key) => new() { Kind = kind, Key = key, Scene = "Bay_01" };
        var r = new VisualResult { Findings = [F("extra", badge), F("missing", badge + "/Text"), F("elsewhere", badge), F("z", badge), F("extra", "town/post/Bay Gull Smeebug Variant"), F("missing", "town/post/Quest_Board Bay Variant"), F("extra", "town/post/Quest_Board Bay Variant/Plink")] };
        VisualCompare.ApplyAccepted(r, list);
        Check(r.Ignored.Count == 3 && r.Ignored.All(f => f.Ignored!.Contains("quests are personal") && f.Ignored.Contains("2026-12-22")), "visual: accepted quest board notices go to the ignored section with the reason");
        Check(r.Findings.Select(f => f.Kind).SequenceEqual(["elsewhere", "z", "extra", "missing"]), "visual: another kind, the gull and the board itself are still reported");
        r = new VisualResult { Findings = [F("extra", badge)] };
        VisualCompare.ApplyAccepted(r, [new VisualAccepted { scene = "Other_*", @object = "*", kinds = ["extra"] }]);
        Check(r.Findings.Count == 1, "visual: an entry for another scene accepts nothing");
    }

    private static void ImportanceMap() {
        var w = new VisualConfig();
        var hero = new List<(double x, double y)> { (0, 0) };
        Check(VisualCompare.Weight(1, 0, hero, w) == 1 && VisualCompare.Weight(7.5, 0, hero, w) is > 0.6 and < 0.7 && VisualCompare.Weight(40, 0, hero, w) == 0.3 && VisualCompare.Weight(0, 0, [], w) == 0.3,
            "visual: weight 1 at a hero, falling smoothly to the floor, never 0");

        // camera (50,10), 320x180 for 28.7x16.2 units, hero at the left edge; a block of the given brightness step at (x0..x1 pixels)
        VisualResult Block(bool map, int x0, int x1, int y0, int y1, int step, double heroX = 38) {
            void Hero(VisualSample s) => s.heroes.Add(new VisualHero { x = heroX, y = 10 });
            var plain = Image((_, _) => 60);
            var other = Image((x, y) => x >= x0 && x < x1 && y >= y0 && y < y1 ? (byte) (60 + step) : (byte) 60);
            return VisualCompare.Run(Side(true, all: s => { plain(s); Hero(s); }), Side(false, offset: 0.06, all: s => { other(s); Hero(s); }), new VisualConfig { Importance = map });
        }

        var off = Block(false, 280, 320, 80, 100, 30);
        var on = Block(true, 280, 320, 80, 100, 30);
        Check(off.Findings is [{ Kind: "tiles" }] && on.Findings.Count == 0, "visual: a faint difference far from everything is dropped by the map only: " + Show(off) + " / " + Show(on));
        on = Block(true, 280, 320, 80, 100, 90);
        Check(on.Findings is [{ Kind: "tiles", Weight: 0.3 }], "visual: a strong difference far away is still found: " + Show(on));
        on = Block(true, 0, 320, 0, 80, 30, heroX: -100);
        Check(on.Findings is [{ Kind: "tiles" }] && on.Findings[0].Tiles.Count == 64, "visual: a faint difference over much of the picture is found whatever the weights: " + Show(on));
        // hero at x 50 = pixel 160: a block 1.6 units beside it lies inside the old mask, outside the hero itself
        off = Block(false, 180, 200, 80, 100, 90, heroX: 50);
        on = Block(true, 180, 200, 80, 100, 90, heroX: 50);
        Check(off.Findings.Count == 0 && on.Findings is [{ Kind: "tiles", Weight: 1 }], "visual: with the map the ring around a hero is compared: " + Show(off) + " / " + Show(on));
        // a figure 3 pixels further in one game: next to a hero that is lag, not a difference
        Action<VisualSample> Figure(int at) => s => { Image((x, y) => x >= at && x < at + 8 && y >= 70 && y < 110 ? (byte) 220 : (byte) 60)(s); s.heroes.Add(new VisualHero { x = 50, y = 10 }); };
        var lag = VisualCompare.Run(Side(true, all: Figure(184)), Side(false, offset: 0.06, all: Figure(187)), new VisualConfig { Importance = true });
        Check(lag.Findings.Count == 0, "visual: a few pixels of lag next to a hero are no difference: " + Show(lag));

        var r = Pair(l => { l.RemoveAll(i => i.key == "Banner"); l.RemoveAll(i => i.key == "Lantern"); }, s => s.heroes.Add(new VisualHero { x = 45, y = 9 }),
            l => { });
        var doc = r.Findings.OrderByDescending(f => f.Weight).Select(f => f.Key).ToList();
        Check(doc is ["Lantern", "Banner"] && r.Findings.First(f => f.Key == "Lantern").Weight > r.Findings.First(f => f.Key == "Banner").Weight, "visual: findings carry the weight of their place: " + string.Join(", ", r.Findings.Select(f => $"{f.Key} {f.Weight:0.##}")));
    }

    private static Action<VisualSample> Room(string darkness = "0", double ambient = 0.5, double heroX = 45, double fade = 0, string effects = "CameraBlurPlane") => s => {
        s.heroes.Add(new VisualHero { name = "local", x = heroX, y = 10 });
        s.settings = new Dictionary<string, string> {
            ["darknessLevel"] = darkness, ["ambientLight.r"] = ambient.ToString(System.Globalization.CultureInfo.InvariantCulture), ["camera.effects"] = effects,
            ["fade"] = fade.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        s.fade = fade;
    };

    private static void RoomSettings() {
        VisualResult Cmp(Action<VisualSample> client, double secs = 8) =>
            VisualCompare.Run(Side(true, secs: secs, all: Room()), Side(false, offset: 0.06, secs: secs, all: client), new VisualConfig());
        var r = Cmp(Room());
        Check(r.Findings.Count == 0, "visual: equal room settings give nothing: " + Show(r));
        r = Cmp(Room(darkness: "2"));
        Check(r.Findings is [{ Kind: "setting", Key: "darknessLevel" }] && r.Findings[0].Detail == "host 0, client 2", "visual: a darker arena is a setting difference with both values: " + Show(r));
        r = Cmp(Room(ambient: 0.53, effects: "BloomOptimized,CameraBlurPlane"));
        Check(r.Findings is [{ Key: "camera.effects" }], "visual: a camera effect left on is found, a tiny light difference is not: " + Show(r));
        r = Cmp(Room(darkness: "2", heroX: 55));
        Check(r.Findings.Count == 0, "visual: settings are not compared while the heroes are apart: " + Show(r));
        r = Cmp(s => Room(darkness: s.seq is 6 or 7 ? "2" : "0")(s));
        Check(r.Findings.Count == 0, "visual: a short setting difference is not reported: " + Show(r));
        r = Cmp(Room(fade: 1), 12);
        Check(r.Findings is [{ Kind: "setting", Key: "fade" }] && r.Compared == 0, "visual: a screen that stays faded is found although the pairs are gated out: " + Show(r));
        r = Cmp(s => Room(fade: s.seq is >= 4 and <= 10 ? 1 : 0)(s), 12);
        Check(r.Findings.Count == 0, "visual: a fade of 3 s is not reported: " + Show(r));
        r = Cmp(s => s.heroes.Add(new VisualHero { name = "local", x = 45, y = 10 }));
        Check(r.Findings.Count == 0, "visual: a recording without settings still compares: " + Show(r));
    }

    private static void Explanations() {
        var cfg = new VisualConfig();
        var still = Image((_, _) => 60);
        // the lantern at (45, 9): camera (50,10) puts it at pixel (104, 80); a second block top right has no object
        var lantern = Image((x, y) => x >= 90 && x < 120 && y >= 70 && y < 95 ? (byte) 200 : (byte) 60);
        var corner = Image((x, y) => x >= 90 && x < 120 && y >= 70 && y < 95 || x >= 280 && y >= 150 ? (byte) 200 : (byte) 60);
        (VisualResult r, List<VisualFinding> tiles) Explained(Action<VisualSample> client, Action<List<VisualItem>>? edit = null, List<VisualAccepted>? accepted = null, Action<VisualSample>? host = null) {
            var a = Side(true, all: host ?? still);
            var b = Side(false, edit, 0.06, all: client);
            var r = VisualCompare.Run(a, b, cfg);
            VisualCompare.ApplyAccepted(r, accepted ?? []);
            VisualCompare.Group(r.Findings, cfg);
            VisualCompare.Explain(r, a, b, cfg);
            return (r, r.Findings.Where(f => f.Tiles.Count > 0).ToList());
        }

        static void NoLantern(List<VisualItem> l) => l.RemoveAll(i => i.key.StartsWith("Lantern", StringComparison.Ordinal));
        var (res, tiles) = Explained(corner, NoLantern);
        var part = tiles.FirstOrDefault(f => f.Explainer != null);
        var rest = tiles.FirstOrDefault(f => f.Kind == "unexplained");
        Check(tiles.Count == 2 && part?.Explainer?.Key.StartsWith("Lantern", StringComparison.Ordinal) == true && rest is { Tiles.Count: > 0 } && rest.Detail.Contains("15,0") && !part.Detail.Contains("15,0"),
            "visual: tiles on a missing object are explained by it, the others are unexplained: " + string.Join("; ", tiles.Select(f => f.Kind + " " + f.Detail)));
        (res, tiles) = Explained(lantern);
        Check(tiles is [{ Kind: "unexplained" }], "visual: without an object or setting finding the picture difference is unexplained");
        (res, tiles) = Explained(s => { corner(s); Room(darkness: "2")(s); }, host: s => { still(s); Room()(s); });
        Check(tiles is [{ Kind: "tiles" }] && tiles[0].Explainer is { Kind: "setting" }, "visual: a differing setting explains the picture");
        (res, tiles) = Explained(lantern, NoLantern, [new VisualAccepted { @object = "Lantern*", kinds = ["missing"], reason = "x", by = "x", date = "x" }]);
        Check(tiles.Count == 0 && res.Ignored.Any(f => f.Explainer != null && f.Tiles.Count > 0), "visual: what an accepted difference explains is ignored with it");
    }

    private static void OwnChanges() {
        var cfg = new VisualConfig();
        // one object whose value follows f(time); the two games use different f
        VisualResult Cmp(Action<VisualItem, double> host, Action<VisualItem, double> client) {
            Action<VisualSample> Add(Action<VisualItem, double> f) => s => {
                var i = new VisualItem { key = "Fall/water", x = 52, y = 9 };
                f(i, (s.t - 1_000_000) / 1000.0);
                i.cx = i.x;
                i.cy = i.y;
                s.items.Add(i);
            };
            return VisualCompare.Run(Side(true, secs: 30, all: Add(host)), Side(false, offset: 0.06, secs: 30, all: Add(client)), cfg);
        }

        static double Rnd(double t, int seed) => new Random((int) Math.Round(t * 2) * 31 + seed).NextDouble();
        Action<VisualItem, double> Sizes(int seed) => (i, t) => i.sx = 2 + 4 * Rnd(t, seed);
        var r = Cmp(Sizes(1), Sizes(2));
        Check(r.Findings.Count == 0, "visual: random sizes on both sides are noise: " + Show(r));
        r = Cmp(Sizes(1), (i, t) => i.sx = 9 + 4 * Rnd(t, 2));
        Check(r.Findings is [{ Kind: "scale" }], "visual: sizes outside the other side's range are found: " + Show(r));
        r = Cmp((i, t) => i.sx = 4 + 2 * Math.Sin(t * 0.4), (i, _) => i.sx = 3);
        Check(r.Findings.Any(f => f.Kind == "scale"), "visual: a size that stays fixed while the other side's changes is found: " + Show(r));
        r = Cmp((i, t) => i.a = Rnd(t, 1), (i, t) => i.a = Rnd(t, 2));
        Check(r.Findings.Count == 0, "visual: random alpha on both sides is noise: " + Show(r));
        r = Cmp((i, t) => i.sx = Rnd(t, 1) < 0.5 ? -1 : 1, (i, t) => i.sx = Rnd(t, 2) < 0.5 ? -1 : 1);
        Check(r.Findings.Count == 0, "visual: flipping by itself on both sides is noise: " + Show(r));
        Action<VisualItem, double> Strand(int seed) => (i, t) => i.y = 9 + 0.8 * Rnd(t, seed);
        r = Cmp(Strand(1), Strand(2));
        Check(r.Findings.Count == 0, "visual: a strand that jitters is noise: " + Show(r));
        // a slow sea (amplitude 1) half a cycle out of step covers the same range but is not its own jitter
        Action<VisualItem, double> Sea(double phase) => (i, t) => i.y = 9 + 0.5 * Math.Sin(t * 0.8 + phase);
        r = Cmp(Sea(0), Sea(Math.PI));
        Check(r.Findings.Count > 0 && r.Findings.All(f => f.Kind == "elsewhere"), "visual: a sea out of step is still found: " + Show(r));
        r = Cmp((i, t) => { i.role = "gameplay"; i.sx = 2 + 4 * Rnd(t, 1); }, (i, t) => { i.role = "gameplay"; i.sx = 2 + 4 * Rnd(t, 2); });
        Check(r.Findings.Any(f => f.Kind == "scale"), "visual: the rule never applies to known gameplay objects: " + Show(r));

        // several static strands at random places, one 0.6 lower: not a water level
        VisualResult Strands(int count) {
            Action<VisualSample> Add(double down) => s => {
                for (var k = 0; k < count; k++) s.items.Add(new VisualItem { key = "Strand", x = 48 + 3 * k, y = 9 - (k == 0 ? down : 0), cx = 48 + 3 * k, cy = 9 });
            };
            return VisualCompare.Run(Side(true, all: Add(0)), Side(false, offset: 0.06, all: Add(0.6)), cfg);
        }

        var many = Strands(4);
        var one = Strands(1);
        Check(many.Findings.Count == 0 && one.Findings is [{ Kind: "elsewhere" }], "visual: 0.6 lower counts for a single object, not for one of several static ones: " + Show(many) + " / " + Show(one));
    }

    private static void Joined() {
        var cfg = new VisualConfig();
        var b = Side(false, offset: 0.06, secs: 30, all: s => {
            // the flame is gone twice
            if (s.seq is >= 10 and <= 18 or >= 30 and <= 50) s.items.RemoveAll(i => i.key == "Lantern/flame");
        });
        var a = Side(true, secs: 30);
        var r = VisualCompare.Run(a, b, cfg);
        var before = r.Findings.Count;
        VisualCompare.Group(r.Findings, cfg);
        VisualCompare.Join(r, cfg);
        Check(before == 2 && r.Findings is [{ Kind: "missing", Times: 2, Seconds: > 13 and < 15 }], $"visual: repeats join into one line with times and total seconds: {before} -> {Show(r)}");
        var f = r.Findings[0];
        var box = VisualCompare.Box(f, a[f.PairA], b[f.PairB]);
        var there = VisualCompare.Box(f, b[f.PairB], a[f.PairA]);
        // camera (50,10), flame at (45,10): 5 units left of the middle of a 28.7 unit wide picture, size not recorded (1 unit assumed)
        Check(box is var (rect, drawn) && drawn && rect is [> 85 and < 95, > 76 and < 82, > 107 and < 118, > 98 and < 104] && there is var (_, shown) && !shown,
            "visual: the box of a finding in each picture, marked where the object is not drawn: " + (box is var (q, _) ? string.Join(",", q) : "none"));
        var two = VisualCompare.Run(a, Side(false, l => { l.RemoveAll(i => i.key == "Lantern/flame"); l.RemoveAll(i => i.key == "Pod"); }, 0.06, secs: 30), cfg);
        VisualCompare.Join(two, cfg);
        Check(two.Findings.Count(x => x.Kind == "missing") == 3, "visual: different objects, also two of one key, stay apart: " + Show(two));
    }

    // a splash that plays for one second, six times
    private static Action<VisualSample> Splash(string parent = "Whale extra", string name = "splash", double x = 52, string kind = "p") => s => {
        var sec = (s.t - 1_000_000) / 1000.0;
        if (sec % 5 < 1.0) s.items.Add(new VisualItem { key = "Room/" + parent + "/" + name, kind = kind, x = x, y = 9, cx = x, cy = 9 });
    };

    private static void OneSided() {
        var cfg = new VisualConfig();
        VisualResult Cmp(Action<VisualSample>? host, Action<VisualSample>? client, double secs = 30) =>
            VisualCompare.Run(Side(true, secs: secs, all: host), Side(false, offset: 0.06, secs: secs, all: client), cfg);

        var r = Cmp(Splash(), null);
        Check(r.Findings is [{ Kind: "one-sided", Times: 5 }] && r.Findings[0].Detail.Contains("on the host, never on the client"), "visual: an effect that repeats on one side only is reported: " + Show(r));
        r = Cmp(null, Splash(kind: "s"));
        Check(r.Findings is [{ Kind: "one-sided" }] && r.Findings[0].Detail.Contains("on the client, never"), "visual: also a sprite, also the other way round: " + Show(r));
        r = Cmp(Splash(), Splash());
        Check(r.Findings.Count == 0, "visual: an effect on both sides is nothing: " + Show(r));
        r = Cmp(Splash(), null, secs: 10);
        Check(r.Findings.Count == 0, "visual: twice is not enough: " + Show(r));
        r = Cmp(Splash("Whale extra"), Splash("Other parent/Whale extra"));
        Check(r.Findings.Count == 0, "visual: a different parent further up is the same object: " + Show(r));
        r = Cmp(Splash("Whale extra"), Splash("Copy"));
        Check(r.Findings.Count == 0, "visual: the same name at the same place under another parent is the same object: " + Show(r));
        r = Cmp(Splash(), s => s.camX += 40);
        Check(r.Findings.All(f => f.Kind != "one-sided"), "visual: not counted while the other game looks elsewhere: " + Show(r));
        r = Cmp(Splash(), s => s.gameState = "PAUSED");
        Check(r.Findings.All(f => f.Kind != "one-sided"), "visual: not counted while the other game is not in play: " + Show(r));
        // a flash shorter than the sampling gap: each time caught once or not at all
        static void Flash(VisualSample s) {
            if ((s.t - 1_000_000) % 5000 < 300) s.items.Add(new VisualItem { key = "Room/Boss/flash", x = 52, y = 9, cx = 52, cy = 9 });
        }
        r = Cmp(Flash, null);
        Check(r.Findings.Count == 0, "visual: what is seen in one sample at a time is not reported as one-sided: " + Show(r));
        r = Cmp(s => { Splash()(s); s.zoom = 1; }, s => s.held = true);
        Check(r.Compared == 0 && r.Findings is [{ Kind: "one-sided" }], "visual: found although no pair is compared: " + Show(r));
    }

    private static void NoInput() {
        VisualResult Cmp(Action<VisualSample> client) => Pair(clientEdit: l => l.RemoveAll(i => i.key == "Lantern"), clientAll: client);
        var r = Cmp(s => { s.heroControl = false; s.held = false; });
        Check(r.Compared > 10 && r.Unsure == 0 && r.Findings.Count == 1, $"visual: a hero who only has no input is compared: {r.Compared} {Show(r)}");
        r = Cmp(s => { s.heroControl = false; s.held = true; });
        Check(r.Compared == 0, "visual: a cutscene or dialogue is not compared");
        r = Cmp(s => s.heroControl = false);
        Check(r.Compared > 10 && r.Unsure == r.Compared, $"visual: an old recording without input is compared and counted as unsure: {r.Compared} {r.Unsure}");
        r = Cmp(s => { if (s.seq > 11) s.heroControl = false; });
        Check(r.Compared is > 0 and <= 11, $"visual: an old recording with a stretch without control does not compare that stretch: {r.Compared}");
        r = VisualCompare.Run(Side(true, all: Cutscene), Side(false, offset: 0.06, all: Cutscene), new VisualConfig());
        Check(r.Compared == 0, $"visual: an old recording of a sequence that runs into cutscene scenes is not compared: {r.Compared}");
        static void Cutscene(VisualSample s) { s.heroControl = false; if (s.seq > 5) s.gameState = "CUTSCENE"; }
        r = Cmp(s => { s.heroControl = false; s.zoom = 1.2; });
        Check(r.Compared == 0, "visual: an old recording with another camera zoom is not compared");
    }

    // rocks that fall for 1 s, at x = 40, 46, 52... every 3 s; each side may shift them in time or place
    private static Action<VisualSample> Rocks(Func<int, double> late, double aside = 0) => s => {
        var sec = (s.t - 1_000_000) / 1000.0;
        for (var k = 0; k < 9; k++) {
            var age = sec - (2 + 3 * k + late(k));
            if (age < 0 || age >= 1.1) continue;
            double x = 36 + 13 * (k % 3) + aside, y = 16 - 8 * age;
            s.items.Add(new VisualItem { key = "Boulder/Sprites/Sprite" + (k % 2 == 0 ? "" : " (1)"), sprite = "rock", x = x, y = y, cx = x, cy = y });
        }
    };

    private static void Timing() {
        Check(new VisualConfig().Timing, "visual: the out-of-step rule is on by default");
        var cfg = new VisualConfig();
        VisualResult Cmp(Action<VisualSample> client, Action<VisualSample>? host = null) =>
            VisualCompare.Run(Side(true, secs: 30, all: host ?? Rocks(_ => 0)), Side(false, offset: 0.23, secs: 30, all: client), cfg);
        List<VisualFinding> Off(VisualResult r) => r.Findings.Where(f => f.Kind == "out-of-step").ToList();

        var r = Cmp(Rocks(_ => 1.0));
        Check(Off(r) is [var late] && late.Key == "Boulder" && late.Detail.Contains("at another time") && late.Detail.Contains("client later"), "visual: rocks 1 s late are reported once: " + Show(r) + " " + string.Join("|", Off(r).Select(f => f.Detail)));
        r = Cmp(Rocks(_ => 0, aside: 5));
        Check(Off(r) is [var aside] && aside.Detail.Contains("at another place (typically 5.0"), "visual: rocks 5 units aside are reported: " + Show(r) + " " + string.Join("|", Off(r).Select(f => f.Detail)));
        r = Cmp(Rocks(k => k % 2 == 0 ? 0.2 : -0.2));
        Check(Off(r).Count == 0, "visual: rocks with 0.2 s jitter are fine: " + Show(r) + " " + string.Join("|", Off(r).Select(f => f.Detail)));
        r = Cmp(s => { Rocks(_ => 1.0)(s); s.heroes.Add(new VisualHero { name = "local", x = 52, y = 15 }); }, s => { Rocks(_ => 0)(s); s.heroes.Add(new VisualHero { name = "local", x = 52, y = 15 }); });
        Check(Off(r).All(f => f.Times < 9), "visual: appearances at a hero are left out as their own effects: " + Show(r));

        // the client is only in the room from second 8: what it brings along is not an appearance, and nothing before 3 s later counts
        r = Cmp(s => { Rocks(_ => 0)(s); if (s.seq <= 16) s.scene = "Other"; }, Rocks(_ => 0));
        Check(Off(r).Count == 0, "visual: what happened before both had settled in the room does not count: " + Show(r));
        static Action<VisualSample> As(Action<VisualSample> rocks, Action<VisualItem> change) => s => {
            rocks(s);
            foreach (var i in s.items.Where(i => i.sprite == "rock")) change(i);
        };
        r = Cmp(As(Rocks(_ => 1.0), i => i.role = "scenery"), As(Rocks(_ => 0), i => i.role = "scenery"));
        Check(Off(r).Count == 0, "visual: scenery has no timing: " + Show(r));
        r = Cmp(As(Rocks(_ => 1.0), i => i.key = "Slash Impact R"), As(Rocks(_ => 0), i => i.key = "Slash Impact R"));
        Check(Off(r).Count == 0, "visual: a player's own hit effects do not count: " + Show(r));
        // still things that blink: no roles, nothing moves
        static Action<VisualSample> Blink(double late) => s => {
            var sec = (s.t - 1_000_000) / 1000.0 - late;
            if (sec > 2 && sec % 6 < 1) s.items.Add(new VisualItem { key = "Moss/patch", x = 45, y = 8, cx = 45, cy = 8 });
        };
        r = Cmp(Blink(1.5), Blink(0));
        Check(Off(r).Count == 0, "visual: without roles a thing that neither moves nor animates is taken for scenery: " + Show(r));
        // one place flickering on and off in quick succession on both sides
        static Action<VisualSample> Flicker(int seed) => s => {
            var sec = (s.t - 1_000_000) / 1000.0;
            if (new Random((int) (sec * 2) * 7 + seed).NextDouble() < 0.5) s.items.Add(new VisualItem { key = "Fx/spark", clip = "spark", x = 45, y = 8, cx = 45, cy = 8 });
        };
        r = Cmp(Flicker(2), Flicker(1));
        Check(Off(r).Count == 0, "visual: quick flicker at one place is not a timing: " + Show(r));
    }

    // one game's activation log: watching the room all along, plus what is given (times in seconds, on that game's clock)
    private static List<VisualEvent> Log(double secs, IEnumerable<VisualEvent> events) =>
        events.Append(new VisualEvent { scene = "Wisp_02", t0 = 1_000_000, t1 = 1_000_000 + (long) (secs * 1000) }).ToList();

    private static VisualEvent On(string key, double sec, double lasts, double x, double y, double endX = double.NaN, double endY = double.NaN, double heroX = 20, double heroY = 0) => new() {
        key = key, scene = "Wisp_02", role = "gameplay", t0 = 1_000_000 + (long) (sec * 1000), t1 = 1_000_000 + (long) ((sec + lasts) * 1000),
        x = x, y = y, x1 = double.IsNaN(endX) ? x : endX, y1 = double.IsNaN(endY) ? y : endY, hx = heroX, hy = heroY
    };

    private static string Packed(VisualSample s, byte[] rgb) {
        using var raw = new MemoryStream();
        using (var w = new BinaryWriter(raw, System.Text.Encoding.UTF8, true)) VisualPack.Write(w, s, rgb);
        using var packed = new MemoryStream();
        using (var z = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(raw.ToArray());
        return Convert.ToBase64String(packed.ToArray());
    }

    private static void Activations() {
        const double secs = 30;
        // twelve rocks, one every 1.5 s, at five places in turn
        static IEnumerable<VisualEvent> Fall(Func<int, double> late, double aside = 0) => Enumerable.Range(0, 12).Select(k =>
            On("Boulder/Sprites/Sprite", 5 + 1.5 * k + late(k), 0.3, 40 + 5 * (k % 5) + aside, 16, endY: 9));
        var samplesA = Side(true, secs: secs);
        var samplesB = Side(false, offset: 0.23, secs: secs);
        VisualResult Cmp(IEnumerable<VisualEvent> host, IEnumerable<VisualEvent> client, IReadOnlyList<VisualSample>? a = null, IReadOnlyList<VisualSample>? b = null, VisualConfig? cfg = null) =>
            VisualCompare.Run(a ?? samplesA, b ?? samplesB, cfg ?? new VisualConfig(), Log(secs, host), Log(secs, client));
        static string Say(VisualResult r) => Show(r) + " " + string.Join("|", r.Findings.Select(f => f.Detail));

        var r = Cmp(Fall(_ => 0), Fall(_ => 0));
        Check(r.Logged && r.Findings.Count == 0 && r.Judged == 12, $"visual log: rocks in step: nothing, {r.Judged} judged: " + Say(r));
        r = Cmp(Fall(_ => 0), Fall(_ => 1.0));
        Check(r.Findings is [{ Kind: "out-of-step" } late] && late.Detail.Contains("12 of 12") && late.Detail.Contains("client later"), "visual log: rocks 1 s late are reported once: " + Say(r));
        r = Cmp(Fall(_ => 0), Fall(_ => 0, aside: 2));
        Check(r.Findings.Any(f => f.Kind == "out-of-step" && f.Detail.Contains("another place")), "visual log: rocks 2 units aside are reported: " + Say(r));
        r = Cmp(Fall(_ => 0), Fall(_ => 0, aside: 5));
        Check(r.Findings.Any(f => f.Kind == "out-of-step"), "visual log: rocks 5 units aside are reported: " + Say(r));
        r = Cmp(Fall(_ => 0), Fall(k => k % 2 == 0 ? 0.2 : -0.2));
        Check(r.Findings.Count == 0, "visual log: 0.2 s of jitter is fine: " + Say(r));

        static IEnumerable<VisualEvent> Flash(int n) => Enumerable.Range(0, n).Select(k => On("Pods/flash", 6 + 4 * k, 0.1, 47, 9));
        r = Cmp(Flash(3), Flash(3));
        Check(r.Findings.Count == 0, "visual log: a flash of 0.1 s on both sides: nothing: " + Say(r));
        r = Cmp(Flash(3), []);
        Check(r.Findings is [{ Kind: "one-sided" } only] && only.Key == "Pods/flash" && only.Detail.Contains("3 times on the host"), "visual log: a flash of 0.1 s on one side only, 3 times: " + Say(r));
        r = Cmp(Flash(2), []);
        Check(r.Findings.Count == 0, "visual log: twice is not enough: " + Say(r));
        r = Cmp(Flash(3), [], cfg: new VisualConfig { Log = false });
        Check(!r.Logged && r.Findings.Count == 0, "visual log: switched off, the samples alone are judged: " + Say(r));

        // heroes 40 apart: each game has its own camera and hero, the log sees the rocks all the same
        static Action<VisualSample> Hero(double x) => s => { s.camX = x; s.heroes.Add(new VisualHero { name = "local", x = x, y = 9 }); };
        r = Cmp(Fall(_ => 0), Fall(_ => 0), Side(true, secs: secs, all: Hero(20)), Side(false, offset: 0.23, secs: secs, all: Hero(60)));
        Check(r.Findings.All(f => f.Kind is not ("out-of-step" or "one-sided" or "aims-own")), "visual log: heroes 40 apart, rocks in step: no report: " + Say(r));
        // the client only watches from second 12 (still loading): earlier things are nobody's
        var lateLog = Log(secs, Fall(_ => 0).Where(e => e.t0 >= 1_012_000));
        lateLog.Single(e => e.key.Length == 0).t0 = 1_012_000;
        r = VisualCompare.Run(samplesA, samplesB, new VisualConfig(), Log(secs, Fall(_ => 0)), lateLog);
        Check(r.Findings.Count == 0 && r.Judged is > 0 and < 12, $"visual log: nothing before both logs watched the room ({r.Judged} judged): " + Say(r));
        // effects at a hero are that player's own
        r = Cmp(Flash(3), [], Side(true, secs: secs, all: Hero(47)), Side(false, offset: 0.23, secs: secs));
        Check(r.Findings.Count == 0, "visual log: what starts at a hero is that player's own: " + Say(r));
        r = Cmp(Flash(3).Select(e => { e.key = "Slash Impact R"; return e; }), []);
        Check(r.Findings.Count == 0, "visual log: a player's own hit effects stay out: " + Say(r));

        // a log that looked rarely: a start is known only to lie up to `late` before its time
        static IEnumerable<VisualEvent> Late(IEnumerable<VisualEvent> events, long late) => events.Select(e => { e.late = late; return e; });
        r = Cmp(Fall(_ => 0), Late(Fall(_ => 1.0), 2000));
        Check(r.Findings.Count == 0 && r.Unjudged == 12, $"visual log: 1 s apart but looks 2 s apart: not judged ({r.Unjudged}): " + Say(r));
        r = Cmp(Fall(_ => 0), Late(Fall(_ => 1.0), 100));
        Check(r.Findings is [{ Kind: "out-of-step" }] && r.Unjudged == 0, "visual log: 1 s apart with looks 0.1 s apart is off: " + Say(r));
        static List<VisualEvent> Sparse(IEnumerable<VisualEvent> events) {
            var log = Log(secs, events);
            log.Add(new VisualEvent { kind = "slow", scene = "Wisp_02", t0 = 1_000_000, t1 = 1_000_000 + (long) (secs * 1000), late = 400 });
            return log;
        }

        r = VisualCompare.Run(samplesA, samplesB, new VisualConfig(), Log(secs, Flash(3)), Sparse([]));
        Check(r.Findings.Count == 0 && r.Unjudged == 3, $"visual log: a flash shorter than the other log's looks may have been missed ({r.Unjudged}): " + Say(r));
        r = VisualCompare.Run(samplesA, samplesB, new VisualConfig(), Log(secs, Enumerable.Range(0, 3).Select(k => On("Pods/flash", 6 + 4 * k, 0.8, 47, 9))), Sparse([]));
        Check(r.Findings is [{ Kind: "one-sided" }], "visual log: one longer than the looks is missed for real: " + Say(r));
        var packed = Packed(new VisualSample { seq = 7, t = 9, scene = "Wisp_02", held = false, heroes = [new VisualHero { name = "local", x = 1.5 }], items = [new VisualItem { key = "Pod", a = 0.5, frame = 3, dt = 33 }], settings = new() { ["fade"] = "0" }, imgW = 2, imgH = 1 }, [1, 2, 3, 4, 5, 6]);
        var back = VisualPack.Read(packed);
        Check(back is { seq: 7, t: 9, scene: "Wisp_02", held: false, imgW: 2 } && back.heroes[0].x == 1.5 && back.items[0] is { key: "Pod", a: 0.5, frame: 3, dt: 33, sprite: null } &&
              back.settings!["fade"] == "0" && back.img == VisualPack.Image([1, 2, 3, 4, 5, 6]), "visual: a packed sample comes back whole");

        // twenty rocks, each with a sprite under either of two sibling names and dust, falling from a height of its own game's choosing
        static List<VisualEvent> Rocks20(int seed, Func<int, double> aside) {
            var rnd = new Random(seed);
            return Enumerable.Range(0, 20).SelectMany(k => {
                var (sec, x) = (4 + 1.2 * k + rnd.NextDouble() * 0.2, 30 + 9 * (k % 5) + aside(k));
                var height = 40 + rnd.NextDouble() * 20;
                return new[] {
                    On("Rocks/Positioner/particles/falling", sec - 0.3, 1, x, 26),
                    On(rnd.Next(2) == 0 ? "Rocks/Positioner/Sprites/Sprite" : "Rocks/Positioner/Sprites/Sprite (1)", sec, 3, x, height, endY: -2)
                };
            }).ToList();
        }

        r = Cmp(Rocks20(1, _ => 0), Rocks20(2, _ => 0));
        Check(r.Findings.Count == 0, "visual log: 20 rocks, random sibling and height per game: nothing: " + Say(r));
        r = Cmp(Rocks20(1, _ => 0), Rocks20(2, k => k % 4 == 1 ? 4 : 0));
        Check(r.Findings is [{ Kind: "out-of-step" } some] && some.Detail.Contains("at another place (typically 4.0"), "visual log: the same with 5 of them really elsewhere: " + Say(r));
        // a part that only some of the objects show, a different choice in each game, is a look; one that one game never shows is not
        static IEnumerable<VisualEvent> Extra(int seed, Func<int, bool> with) => Rocks20(seed, _ => 0).Concat(Enumerable.Range(0, 20).Where(with)
            .Select(k => On("Rocks/Positioner/particles/crumbs", 4 + 1.2 * k, 0.5, 30 + 9 * (k % 5), 20)));
        r = Cmp(Extra(1, k => k % 3 == 0), Extra(2, k => k % 3 == 1));
        Check(r.Findings.Count == 0, "visual log: a part on some objects, other ones in each game: nothing: " + Say(r));
        r = Cmp(Extra(1, k => k % 2 == 0), Extra(2, k => k == 0));
        Check(r.Findings.Any(f => f.Detail.Contains("without a partner")), "visual log: a part the client mostly lacks is reported: " + Say(r));

        // bursts whose number of splashes differs
        static IEnumerable<VisualEvent> Splashes(Func<int, int> n) => Enumerable.Range(0, 8).SelectMany(k => Enumerable.Range(0, n(k))
            .Select(i => On($"Vines/Pod {k}/shots/burst ({i})/splash", 6 + 2 * k + 0.05 * i, 0.6, 35 + 4 * k, 12))
            .Prepend(On($"Vines/Pod {k}/shots", 6 + 2 * k, 1, 35 + 4 * k, 12)));
        r = Cmp(Splashes(_ => 1), Splashes(k => 1 + k % 3));
        Check(r.Findings.Count == 0, "visual log: more or fewer copies of a part are no difference: " + Say(r));

        // pods side by side, each firing two or three bursts, a different number in each game; one game logs no splash at all for some
        static IEnumerable<VisualEvent> Pods(Func<int, int> n) => Enumerable.Range(0, 12).SelectMany(k => Enumerable.Range(0, n(k)).SelectMany(i => {
            var name = $"Vines/Pod ({k})/shots" + (i == 0 ? "" : $" ({i})");
            var shot = On(name, 6 + 1.5 * k + 0.1 * i, 0.8, 35 + 2 * k, 12);
            return (k + i) % 4 == 0 && n(0) == 2 ? new[] { shot } : [shot, On(name + "/burst (1)/splash", 6.4 + 1.5 * k + 0.1 * i, 0.5, 35 + 2 * k, 12)];
        }));
        r = Cmp(Pods(k => 2), Pods(k => 3 - k % 2));
        Check(r.Findings.Count == 0, "visual log: pods firing another number of bursts in each game: nothing: " + Say(r));

        // new logs say where the pool put a shot: first seen late and elsewhere it is still the same place
        static IEnumerable<VisualEvent> Spawned(double seen) => Enumerable.Range(0, 8).Select(k => {
            var e = On("Shot", 6 + 2 * k, 1.5, 50 + seen, 14);
            (e.spawn, e.st, e.ox, e.oy) = (k + 1, e.t0, 50, 14);
            return e;
        });
        r = Cmp(Spawned(0), Spawned(4));
        Check(r.Findings.Count == 0, "visual log: the pool's spawn place counts, not where it was first seen: " + Say(r));

        // homing shots: one start, each game's shot ends at that game's own hero (heroes at x = 30 on the host and 65 on the client)
        static IEnumerable<VisualEvent> Shots(double endX, double heroX) => Enumerable.Range(0, 4).Select(k =>
            On("Whale/Shot", 6 + 4 * k, 1.5, 50, 14, endX: endX, endY: 8, heroX: heroX, heroY: 8));
        r = Cmp(Shots(30.5, 30), Shots(64.5, 65));
        Check(r.Findings is [{ Kind: "aims-own" } own] && own.Detail.Contains("4 of 4") && own.Detail.Contains("own hero"), "visual log: shots ending at each game's own hero: " + Say(r));
        r = Cmp(Shots(30.5, 30), Shots(30.5, 65));
        Check(r.Findings.Count == 0, "visual log: shots that both chase the host's hero are fine: " + Say(r));

        // how long things stay on
        static IEnumerable<VisualEvent> Dashes(int times, double lasts, double x = 45) => Enumerable.Range(0, times).Select(k => On("Boss/Dash trail", 5 + 8 * k, lasts, x, 9));
        VisualResult Lasting(IEnumerable<VisualEvent> host, IEnumerable<VisualEvent> client) =>
            Cmp(host, client, Side(true, secs: 40), Side(false, offset: 0.23, secs: 40));
        bool Longer(VisualResult x, bool client) => x.Findings.Count(f => f.Kind == "lasts") == 1 && x.Findings.Single(f => f.Kind == "lasts").SecondLonger == client;
        bool None(VisualResult x) => x.Findings.All(f => f.Kind != "lasts");
        r = Lasting(Dashes(3, 1.2), Dashes(3, 5));
        Check(Longer(r, true), "visual lasts: stays on much longer on the client, three times: " + Say(r));
        r = Lasting(Dashes(3, 5), Dashes(3, 1.2));
        Check(Longer(r, false), "visual lasts: and on the host: " + Say(r));
        r = Lasting(Dashes(3, 1.2), Dashes(1, 5).Concat(Dashes(3, 1.2).Skip(1)));
        Check(None(r), "visual lasts: once is chance: " + Say(r));
        r = Lasting(Dashes(3, 4), Dashes(3, 6));
        Check(None(r), "visual lasts: less than twice as long is nothing: " + Say(r));
        r = Lasting(Dashes(3, 0.3), Dashes(3, 1.5));
        Check(None(r), "visual lasts: less than 1.5 s more is nothing: " + Say(r));
        r = Lasting(Dashes(3, 1.2, 200), Dashes(3, 5, 200));
        Check(None(r), "visual lasts: off camera is unknown: " + Say(r));
        static VisualEvent Endless(double sec) {
            var e = On("Boss/Aura", sec, 1, 55, 9);
            e.t1 = 0;
            return e;
        }
        r = Lasting([On("Boss/Aura", 5, 1.2, 55, 9)], [Endless(5)]);
        Check(Longer(r, true) && r.Findings.Single(f => f.Kind == "lasts").Detail.Contains("had not ended"), "visual lasts: one that never ends is enough: " + Say(r));
        r = Lasting([On("Boss/Aura", 37, 1.2, 55, 9)], [Endless(37)]);
        Check(None(r), "visual lasts: the end of the recording cuts it off: nothing known: " + Say(r));
        r = Lasting([On("Boss/Aura", 5, 30, 55, 9)], [Endless(38)]);
        Check(None(r), "visual lasts: what is cut off short may have gone on: " + Say(r));

        Check(VisualKey.Normalize("GlobalPool/Spinner(Clone)/blade") == "Spinner/blade" && VisualKey.Normalize("_GameManager/GlobalPool/A/b") == "A/b" &&
              VisualKey.Normalize("GlobalPool") == "GlobalPool" && VisualKey.Normalize("Room/MyGlobalPool/b") == "Room/MyGlobalPool/b",
            "visual: the object pool and what is above it are no part of a name");

        // a shot with a trail and dust that only the host has: one finding listing the parts
        var shot = Enumerable.Range(0, 5).SelectMany(k => new[] {
            On("entity:9:Boss/sphere", 4 + 4 * k, 0.6, 45, 12), On("entity:9:Boss/sphere/back", 4 + 4 * k, 0.6, 45, 12),
            On("entity:9:Boss/sphere/ground_dust/Puff", 4 + 4 * k, 0.6, 45, 8)
        }).ToList();
        r = Cmp(shot, []);
        Check(r.Findings is [{ Kind: "one-sided", Key: "entity:9:Boss/sphere", Count: 3 }] && r.Findings[0].Detail.Contains("back (5x") && r.Findings[0].Detail.Contains("Puff (5x"),
            "visual log: what is one-sided below a one-sided object is its part: " + Say(r));

        // two parts close to the grouping distance: one object in one game, two in the other
        static IEnumerable<VisualEvent> Slams(double off) => Enumerable.Range(0, 8).SelectMany(k => new[] {
            On("entity:9:Boss/Slam", 4 + 3 * k, 0.3, 40 + 3 * k - (k < 4 ? off : 0), 9), On("entity:9:Boss/Dust", 4.57 + 3 * k, 1.5, 40.9 + 3 * k, 8)
        });
        r = Cmp(Slams(0), Slams(0.8));
        Check(r.Findings.Count == 0, "visual log: parts cut into objects differently still find their partners: " + Say(r));
    }

    // a row of the same thing at x = 30, 40 ... 90; each game records only what its camera (centre camX, about 29 wide) has in view
    private static Action<VisualSample> Row(double camX, Action<VisualItem, double>? change = null) => s => {
        s.items.Clear();
        s.camX = camX;
        var sec = (s.t - 1_000_000) / 1000.0;
        for (var x = 30; x <= 90; x += 10) {
            if (Math.Abs(x - camX) > 14) continue;
            var i = new VisualItem { key = "Row/post", sprite = "post", x = x, y = 9, cx = x, cy = 9 };
            change?.Invoke(i, sec);
            s.items.Add(i);
        }
    };

    private static void CamerasApart() {
        var cfg = new VisualConfig();
        VisualResult Cmp(Action<VisualSample> host, Action<VisualSample> client) =>
            VisualCompare.Run(Side(true, secs: 30, all: host), Side(false, offset: 0.06, secs: 30, all: client), cfg);
        var r = Cmp(Row(50), Row(72));
        Check(r.Findings.Count == 0, "visual: cameras apart, a row of equal things: no missing, extra or elsewhere: " + Show(r));
        r = Cmp(Row(50), Row(120));
        Check(r.Findings.Count == 0 && Flows.VisualCheck.Warnings(r, cfg).Any(w => w.StartsWith("CAMERAS APART")), "visual: cameras with nothing in common are said, not judged: " + Show(r));
        // one in the middle of the shared part is gone on the client
        r = Cmp(Row(50), s => { Row(56)(s); s.items.RemoveAll(i => i.x == 50); });
        Check(r.Findings.Any(f => f.Kind == "missing" && f.Detail.Contains("(50,")) && r.Findings.All(f => f.Kind == "missing"), "visual: cameras apart, one missing in the shared part is found: " + Show(r));

        // rocks falling one after another along the row, the same in both games: nothing is out of step or one-sided
        static Action<VisualSample> Drops(double camX, double late = 0) => s => {
            s.items.Clear();
            s.camX = camX;
            var sec = (s.t - 1_000_000) / 1000.0 - late;
            for (var k = 0; k < 40; k++) {
                var age = sec - (2 + 0.7 * k);
                double x = 30 + 10 * (k * 3 % 7), y = 16 - 8 * age;
                if (age is < 0 or >= 1.1 || Math.Abs(x - camX) > 14) continue;
                s.items.Add(new VisualItem { key = "Boulder/Sprites/Sprite", sprite = "rock", x = x, y = y, cx = x, cy = y });
                s.items.Add(new VisualItem { key = "Boulder/Splash/dust", kind = "p", x = x, y = 9, cx = x, cy = 9 });
            }
        };
        r = Cmp(Drops(50), Drops(72));
        Check(r.Findings.Count == 0 && r.OutOfView > 0, $"visual: cameras apart, rocks in step: nothing, and {r.OutOfView} left unjudged: " + Show(r));
        r = Cmp(Drops(50), Drops(56, late: 1.2));
        Check(r.Findings.Any(f => f.Kind == "out-of-step" && f.Detail.Contains("another time")), "visual: cameras apart, rocks late in the shared part are still found: " + Show(r));

        // pooled leftovers: switched on where they last played, other places in each game
        static Action<VisualSample> Pops(double dx) => s => {
            var sec = (s.t - 1_000_000) / 1000.0;
            if (sec >= 5) s.items.Add(new VisualItem { key = "Pool/pop", role = "scenery", sprite = "flash", x = 45 + dx, y = 8, cx = 45 + dx, cy = 8 });
            if (sec >= 5) s.items.Add(new VisualItem { key = "Pool/pop2", role = "scenery", sprite = "ring", a = 0, x = 47 + dx, y = 8, cx = 47 + dx, cy = 8 });
        };
        r = VisualCompare.Run(Side(true, secs: 20, all: Pops(0)), Side(false, offset: 0.06, secs: 20, all: Pops(3)), cfg);
        Check(r.Findings.All(f => f.Kind != "elsewhere"), "visual: finished effects left switched on are not elsewhere: " + Show(r));
    }

    private static void ShortThings() {
        var cfg = new VisualConfig();
        // a flash at another place in each game, each time caught once: no telling whether it is the same one
        static Action<VisualSample> Dash(double shift) => s => {
            var sec = (s.t - 1_000_000) / 1000.0;
            for (var k = 0; k < 6; k++) {
                if (sec - (3 + 4 * k) is < 0 or >= 0.45) continue;
                double x = 40 + 4 * k + shift;
                s.items.Add(new VisualItem { key = "Boss/Dash Burst", sprite = "burst", clip = "burst", x = x, y = 9, cx = x, cy = 9 });
            }
        };
        var r = VisualCompare.Run(Side(true, secs: 30, all: Dash(0)), Side(false, offset: 0.06, secs: 30, all: Dash(9)), cfg);
        Check(r.Findings.Count == 0, "visual: things shorter than two sampling gaps are never missing or elsewhere: " + Show(r));
    }

    private static void Coverage() {
        var cfg = new VisualConfig();
        var r = Pair(clientAll: s => { if (s.seq > 4) s.gameState = "CUTSCENE"; });
        var w = Flows.VisualCheck.Warnings(r, cfg);
        Check(w.Any(x => x.StartsWith("INCOMPLETE: only 4 of 16")), "visual: under half compared is said: " + string.Join(" | ", w));
        r = Pair();
        w = Flows.VisualCheck.Warnings(r, cfg);
        Check(w is [var only] && only.StartsWith("PICTURES NOT COMPARED: ") && only.Contains("no picture recorded"), "visual: missing pictures are said with the reason: " + string.Join(" | ", w));
        VisualResult With(double dy) {
            var a = Side(true, all: Image((_, _) => 0));
            return VisualCompare.Run(a, Side(false, offset: 0.06, all: s => { Image((_, _) => 0)(s); s.camY += dy; }), cfg);
        }

        w = Flows.VisualCheck.Warnings(With(-1.5), cfg);
        Check(w is [var cam] && cam.Contains("cameras are not at the same place"), "visual: cameras apart are the reason: " + string.Join(" | ", w));
        w = Flows.VisualCheck.Warnings(With(0), cfg);
        Check(w.Count == 0, "visual: a complete comparison has no warning: " + string.Join(" | ", w));
    }

    // three recordings in a folder, compared as `--replay` does it
    private static (List<JsonNode> found, List<JsonNode> every, string incomplete, string dir) Replay3(List<VisualSample> host, List<VisualSample> one, List<VisualSample>? two,
        List<VisualEvent>[]? logs = null) {
        var dir = Path.Combine(Path.GetTempPath(), "harness-visual3-" + Guid.NewGuid().ToString("N")[..8]);
        VisualCheck.WriteSamples(Path.Combine(dir, "host.jsonl"), host);
        VisualCheck.WriteSamples(Path.Combine(dir, "client.jsonl"), one);
        if (two != null) VisualCheck.WriteSamples(Path.Combine(dir, "client2.jsonl"), two);
        File.WriteAllText(Path.Combine(dir, "meta.json"), "{\"client2\":\"c\"}");
        for (var i = 0; logs != null && i < 3; i++)
            File.WriteAllLines(Path.Combine(dir, VisualThree.Files[i] + ".events.jsonl"),
                logs[i].Select(e => JsonSerializer.Serialize(e, new JsonSerializerOptions { IncludeFields = true })));
        var console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try {
            VisualCheck.Command(new Args(["--replay", dir])).GetAwaiter().GetResult();
        } finally {
            Console.SetOut(console);
        }

        var j = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "summary.json")))!;
        return (j["findings"]!.AsArray().Select(x => x!).ToList(), j["everyGame"]?.AsArray().Select(x => x!).ToList() ?? [], (string?) j["incomplete"] ?? "", dir);
    }

    private static void Three() {
        static List<VisualSample> Game(int n, Action<List<VisualItem>>? edit = null, double secs = 8, Action<VisualSample>? all = null) =>
            Side(n == 0, edit, n * 0.05, secs, all);
        static string Say(IEnumerable<JsonNode> f) => string.Join("; ", f.Select(x => $"[{x["verdict"]}] {x["kind"]} {x["object"]}"));
        static void NoFlame(List<VisualItem> l) => l.RemoveAll(i => i.key == "Lantern/flame");
        static void Lever(List<VisualItem> l) => l.Add(new VisualItem { key = "Lever", x = 50, y = 9, cx = 50, cy = 9 });
        var dirs = new List<string>();
        (List<JsonNode> found, List<JsonNode> every, string incomplete, string dir) Run(List<VisualSample> h, List<VisualSample> a, List<VisualSample>? b, List<VisualEvent>[]? logs = null) {
            var r = Replay3(h, a, b, logs);
            dirs.Add(r.dir);
            return r;
        }

        bool One((List<JsonNode> found, List<JsonNode> every, string incomplete, string dir) r, string verdict, string obj, string priority = "high") =>
            r.found.Count == 1 && ((string) r.found[0]["verdict"]!).StartsWith(verdict, StringComparison.Ordinal) && (string) r.found[0]["object"]! == obj &&
            (string) r.found[0]["priority"]! == priority && r.every.Count == 0;

        try {
            var r = Run(Game(0), Game(1), Game(2));
            Check(r.found.Count == 0 && r.every.Count == 0, "visual three: three good games give nothing: " + Say(r.found));
            r = Run(Game(0), Game(1, NoFlame), Game(2));
            Check(One(r, "client 1 is off", "Lantern/flame"), "visual three: the first client lacks something: " + Say(r.found));
            r = Run(Game(0), Game(1), Game(2, Lever));
            Check(One(r, "client 2 is off", "Lever"), "visual three: the second client has something extra: " + Say(r.found));
            r = Run(Game(0, Lever), Game(1), Game(2));
            Check(One(r, "only the host has it", "Lever"), "visual three: only the host has it: " + Say(r.found));
            r = Run(Game(0, NoFlame), Game(1), Game(2));
            Check(One(r, "only the host lacks it", "Lantern/flame"), "visual three: only the host lacks it: " + Say(r.found));

            // a decoration each game places for itself
            static Action<List<VisualItem>> Skull(double x) => l => l.Add(new VisualItem { key = "Deco/skull", sprite = "skull", x = x, y = 9, cx = x, cy = 9 });
            r = Run(Game(0, Skull(44)), Game(1, Skull(50)), Game(2, Skull(56)));
            var md = File.ReadAllText(Path.Combine(r.dir, "summary.md"));
            Check(r.found.Count == 0 && r.every.Count == 1 && md.Contains("## Differences (0)") && md.Contains("## Different in every game: chance, not counted (1)"),
                $"visual three: placed at random in every game: its own section, not counted ({r.every.Count}): " + Say(r.found));
            // and rocks at random moments and places, from the logs
            static List<VisualEvent> Rocks(int seed) {
                var rnd = new Random(seed);
                return Log(30, Enumerable.Range(0, 14).Select(k => On("Rocks/rock", 5 + 1.6 * k + rnd.NextDouble(), 0.5, 35 + rnd.Next(10) * 3, 12)));
            }

            r = Run(Game(0, secs: 30), Game(1, secs: 30), Game(2, secs: 30), [Rocks(1), Rocks(2), Rocks(3)]);
            Check(r.found.Count == 0 && r.every.Count == 1, $"visual three: random rocks in every game are chance ({r.every.Count}): " + Say(r.found));
            static List<VisualEvent> Flashes(int n) => Log(30, Enumerable.Range(0, n).Select(k => On("Pods/flash", 6 + 4 * k, 0.1, 47, 9)));
            r = Run(Game(0, secs: 30), Game(1, secs: 30), Game(2, secs: 30), [Flashes(3), Flashes(0), Flashes(3)]);
            Check(One(r, "client 1 is off", "Pods/flash"), "visual three: a flash one client never shows, from the logs: " + Say(r.found));

            // the second client is elsewhere for the first 10 s of 30
            static void Late(VisualSample s) {
                if (s.t < 1_010_000) s.scene = "Other_Room";
            }

            r = Run(Game(0, secs: 30), Game(1, NoFlame, 30), Game(2, secs: 30, all: Late));
            Check(One(r, "client 1 is off", "Lantern/flame"), "visual three: a game that joins later still judges what lasts: " + Say(r.found));
            r = Run(Game(0, secs: 30), Game(1, secs: 30, all: s => { if (s.t < 1_006_000) NoFlame(s.items); }), Game(2, secs: 30, all: Late));
            Check(One(r, "only two could judge", "Lantern/flame", "normal"), "visual three: what was over before it joined is left to the two: " + Say(r.found));

            // one clock measured 0.9 s off this machine's for two games, the third not measured: no shift
            var dir = Replay3(Game(0), Game(1), Game(2)).dir;
            dirs.Add(dir);
            File.WriteAllText(Path.Combine(dir, "meta.json"), "{\"client2\":\"c\",\"clocks\":{\"host\":{\"offsetMs\":-900},\"client\":{\"offsetMs\":-900}}}");
            var console = Console.Out;
            Console.SetOut(TextWriter.Null);
            VisualCheck.Command(new Args(["--replay", dir])).GetAwaiter().GetResult();
            Console.SetOut(console);
            var again = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "summary.json")))!;
            Check(again["findings"]!.AsArray().Count == 0 && !((string?) again["incomplete"])!.Contains("INCOMPLETE"), "visual three: a game whose clock was not measured is not shifted: " + (string?) again["incomplete"]);

            static int Look((List<JsonNode> found, List<JsonNode> every, string incomplete, string dir) r) =>
                (int) JsonNode.Parse(File.ReadAllText(Path.Combine(r.dir, "summary.json")))!["needsLook"]!;
            var flat = Image((_, _) => 60);
            var mark = Image((x, y) => x < 40 && y < 20 ? (byte) 200 : (byte) 60);
            Action<VisualSample> Marked(double from, double to) => s => (s.t >= 1_000_000 + from * 1000 && s.t < 1_000_000 + to * 1000 ? mark : flat)(s);
            r = Run(Game(0, secs: 20, all: flat), Game(1, secs: 20, all: Marked(4, 12)), Game(2, secs: 20, all: flat));
            Check(One(r, "client 1 is off", "image") && Look(r) == 1, "visual three: a lasting picture difference needs a look: " + Say(r.found));
            r = Run(Game(0, secs: 20, all: flat), Game(1, secs: 20, all: Marked(4, 6.5)), Game(2, secs: 20, all: flat));
            Check(One(r, "client 1 is off", "image", "normal") && Look(r) == 0, "visual three: a short picture difference is listed but not counted: " + Say(r.found));

            // smoke that comes and goes by itself in every game; one game misses a few puffs
            static Action<VisualSample> Smoke(bool missing) => s => {
                var sec = (s.t - 1_000_000) / 1000.0;
                if ((int) (sec / 4) % 2 == 0 && !(missing && sec is >= 7 and < 12))
                    s.items.Add(new VisualItem { key = "Deco/smoke", sprite = "smoke", role = "scenery", x = 52, y = 9, cx = 52, cy = 9 });
            };
            r = Run(Game(0, secs: 30, all: Smoke(false)), Game(1, secs: 30, all: Smoke(true)), Game(2, secs: 30, all: Smoke(false)));
            md = File.ReadAllText(Path.Combine(r.dir, "summary.md"));
            Check(One(r, "client 1 is off", "Deco/smoke", "low") && Look(r) == 0 && md.Contains("**Findings that need a look: 0**") && md.Contains("## Low: ambient scenery particles (1)"),
                "visual three: ambient scenery particles go low: " + Say(r.found));
            static void Statue(List<VisualItem> l) => l.Add(new VisualItem { key = "Deco/statue", role = "scenery", x = 50, y = 9, cx = 50, cy = 9 });
            r = Run(Game(0), Game(1, Statue), Game(2));
            Check(One(r, "client 1 is off", "Deco/statue") && Look(r) == 1, "visual three: scenery that stays is not ambient: " + Say(r.found));

            static void Snare(List<VisualItem> l) {
                foreach (var (name, x) in new[] { ("Snare/rope", 40.0), ("Snare/rune", 50.0), ("Trap/loom", 60.0) })
                    l.Add(new VisualItem { key = name, role = "scenery", sprite = "s", x = x, y = 14, cx = x, cy = 14 });
            }
            r = Run(Game(0, Snare, 40), Game(1, secs: 40), Game(2, secs: 40));
            md = File.ReadAllText(Path.Combine(r.dir, "summary.md"));
            Check(r.found.Count == 1 && (string) r.found[0]["section"]! == "from the start" && Look(r) == 0 && md.Contains("quest or save") && md.Contains("Trap/loom"),
                "visual three: scenery one game has from the start is one line: " + Say(r.found));

            static List<VisualEvent> Trail(double lasts) => Log(40, Enumerable.Range(0, 3).Select(k => On("Boss/Dash trail", 5 + 8 * k, lasts, 45, 9)));
            r = Run(Game(0, secs: 40), Game(1, secs: 40), Game(2, secs: 40), [Trail(1.2), Trail(5), Trail(5)]);
            Check(r.found.Count == 1 && (string) r.found[0]["kind"]! == "lasts" && ((string) r.found[0]["verdict"]!).StartsWith("only the host differs", StringComparison.Ordinal) && Look(r) == 1,
                "visual three: both clients keep it on longer than the host: " + Say(r.found));
            r = Run(Game(0, secs: 40), Game(1, secs: 40), Game(2, secs: 40), [Trail(1.2), Trail(5), Trail(1.2)]);
            Check(One(r, "client 1 is off", "Boss/Dash trail") && Look(r) == 1, "visual three: one client keeps it on: " + Say(r.found));
            r = Run(Game(0, secs: 40), Game(1, secs: 40), null, [Trail(1.2), Trail(5), Trail(1.2)]);
            md = File.ReadAllText(Path.Combine(r.dir, "summary.md"));
            Check(r.found.Count == 1 && (bool?) r.found[0]["hint"] == true && md.Contains("## Hints: lasts longer") && md.Contains("## Gameplay differences (0)"),
                "visual: with two games it is only a hint: " + Say(r.found));

            r = Run(Game(0), Game(1, NoFlame), null);
            Check(r.incomplete.Contains("TWO GAMES ONLY: no recording of client 2") && r.found.Count == 1 && (string) r.found[0]["object"]! == "Lantern/flame" && r.found[0]["verdict"] == null,
                "visual three: a missing third recording leaves the pair, with a note: " + r.incomplete);

            var plain = Image((x, _) => (byte) (x / 2));
            r = Run(Game(0, all: plain), Game(1, NoFlame, all: plain), Game(2, all: plain));
            var png = Directory.Exists(Path.Combine(r.dir, "pairs")) ? Directory.GetFiles(Path.Combine(r.dir, "pairs"), "*.png") : [];
            var head = png.Length > 0 ? File.ReadAllBytes(png[0]) : new byte[24];
            Check(png.Length == 1 && head[18] * 256 + head[19] == 968 && head[22] * 256 + head[23] == 192, "visual three: one picture of three, labelled above");
        } finally {
            foreach (var d in dirs.Where(Directory.Exists)) Directory.Delete(d, true);
        }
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
