using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>One value that differs between the two games.</summary>
public sealed record RoomDiffEntry(string Path, string Key, string? Host, string? Client, int Category) {
    public string? Note { get; init; }
    /// <summary>For an object that only one game has: objects in its subtree.</summary>
    public int Objects { get; init; } = 1;
    /// <summary>Nothing to see, hear or bump into here or below, in either game.</summary>
    public bool Unperceived { get; init; }
}

/// <summary>One finding: an object (or "settings") with everything that differs on it and, when it differs as a whole, below it.</summary>
public sealed record RoomFinding(string Path, int Category, List<RoomDiffEntry> Diffs) {
    public int Count { get; init; } = 1;
    public double X { get; init; }
    public double Y { get; init; }
}

public sealed class RoomResult {
    /// <summary>With a baseline: only with late entry. Without one: every difference.</summary>
    public List<RoomFinding> Findings = new();
    /// <summary>With a baseline: what differs there too, where the second player was also in the room from the start.</summary>
    public List<RoomFinding> WheneverSecond = new();
    /// <summary>Differences that no player can see or that are how the sync works; listed with the reason, not reported.</summary>
    public List<RoomDiffEntry> Noise = new();
    /// <summary>Every difference before grouping (what a baseline is matched against).</summary>
    public List<RoomDiffEntry> Entries = new();
    public int Objects, Changing, Transient, UnknownSettings;
    public List<string> Warnings = new();
    internal Dictionary<string, (double x, double y)> Positions = new();
}

/// <summary>
/// Compares two takes of the room of two games (<see cref="RoomSnapshot"/>). What changes between the takes of either game is left out. A synced entity is represented by its
/// live copy in both games (the original on the scene host, the "(Clone)" elsewhere). Pure: no game, no files except <see cref="Read"/>/<see cref="Write"/>.
/// </summary>
public static class RoomCompare {
    public const int Settings = 0, Visible = 1, Colliders = 2, Fsm = 3, Rest = 4;
    public static readonly string[] CategoryNames = ["settings", "visible", "colliders", "fsm", "rest"];
    private const int MaxGreedy = 300;

    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    // Files ------------------------------------------------------------------------------------------------------------

    public static byte[] Write(RoomSnapshot s) {
        using var buffer = new MemoryStream();
        using (var w = new StreamWriter(new GZipStream(buffer, CompressionLevel.Fastest, true), new UTF8Encoding(false))) {
            foreach (var o in s.objects) w.WriteLine(JsonSerializer.Serialize(o, Options));
            var objects = s.objects;
            s.objects = new();
            try {
                w.WriteLine(JsonSerializer.Serialize(s, Options));
            } finally {
                s.objects = objects;
            }
        }

        return buffer.ToArray();
    }

    public static RoomSnapshot Read(byte[] gz) {
        using var r = new StreamReader(new GZipStream(new MemoryStream(gz), CompressionMode.Decompress), Encoding.UTF8);
        var lines = new List<string>();
        while (r.ReadLine() is { } line) if (line.Length > 0) lines.Add(line);
        if (lines.Count == 0) throw new InvalidDataException("empty room snapshot");
        var s = JsonSerializer.Deserialize<RoomSnapshot>(lines[^1], Options)!;
        for (var i = 0; i < lines.Count - 1; i++) s.objects.Add(JsonSerializer.Deserialize<RoomObject>(lines[i], Options)!);
        return s;
    }

    // Values -----------------------------------------------------------------------------------------------------------

    private static bool Near(string? a, string? b, double tol, double relative = 0) {
        if (a == b) return true;
        if (a == null || b == null) return false;
        var x = a.Split(',');
        var y = b.Split(',');
        if (x.Length != y.Length) return false;
        for (var i = 0; i < x.Length; i++) {
            if (x[i] == y[i]) continue;
            // whole numbers are counts, levels and flags: exact
            if (!x[i].Contains('.') && !y[i].Contains('.')) return false;
            if (!double.TryParse(x[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) || !double.TryParse(y[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var q)) return false;
            if (Math.Abs(p - q) > Math.Max(tol, relative * Math.Max(Math.Abs(p), Math.Abs(q)))) return false;
        }

        return true;
    }

    private static string N(double v) => v.ToString("0.0##", CultureInfo.InvariantCulture);

    private static bool Same(string key, string? a, string? b, bool entity, bool volatileCheck) {
        if (volatileCheck) return Near(a, b, key == "position" ? 0.03 : 0.01);
        return key switch {
            "position" => Near(a, b, entity ? 1.5 : 0.15),
            "scale" => Near(a, b, 0.02),
            "renderer.alpha" or "fade.alpha" or "fade2.alpha" => Near(a, b, 0.05),
            _ => Near(a, b, 0.05, 0.01)
        };
    }

    private static Dictionary<string, string> Props(RoomObject o, bool entity) {
        var p = o.c == null ? new Dictionary<string, string>() : new Dictionary<string, string>(o.c);
        // the copy of an entity hangs at the scene root: its place and state are compared in the world
        p["active"] = (entity ? o.hier : o.self) ? "true" : "false";
        p["position"] = entity ? $"{N(o.x)},{N(o.y)},{N(o.z)}" : $"{N(o.lx)},{N(o.ly)},{N(o.lz)}";
        p["scale"] = entity ? $"{N(o.wx)},{N(o.wy)}" : $"{N(o.sx)},{N(o.sy)}";
        return p;
    }

    // One game ---------------------------------------------------------------------------------------------------------

    private sealed class Node {
        public RoomObject O = new();
        public string Name = "";
        public List<Node> Children = new();
        public Node? Parent;
        public bool Entity, Copy;
        public int Index;
    }

    private sealed class Side {
        public List<Node> Roots = new();
        public Dictionary<int, HashSet<string>> Changing = new();
        public HashSet<int> Transient = new();
        public HashSet<string> ChangingSettings = new();
    }

    /// <summary>
    /// One line per object. The walk of the scene takes many frames: an object that is moved to another parent meanwhile (a trap or boulder that lets go) is listed
    /// twice under one instance id. The later line is what it is now; its children hang under that one.
    /// </summary>
    internal static List<RoomObject> Once(List<RoomObject> objects) {
        var last = new Dictionary<int, int>();
        for (var i = 0; i < objects.Count; i++) last[objects[i].id] = i;
        if (last.Count == objects.Count) return objects;
        var kept = Enumerable.Range(0, objects.Count).Where(i => last[objects[i].id] == i).ToList();
        var at = kept.Select((old, now) => (old, now)).ToDictionary(x => x.old, x => x.now);
        return kept.Select(i => {
            var o = objects[i];
            var copy = (RoomObject) Shallow.Invoke(o, null)!;
            copy.p = o.p >= 0 && o.p < objects.Count ? at[last[objects[o.p].id]] : -1;
            return copy;
        }).ToList();
    }

    private static readonly System.Reflection.MethodInfo Shallow = typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    private static Side Build(RoomSnapshot first, RoomSnapshot take) {
        var side = new Side();
        // what changes or comes and goes by itself
        var earlier = Once(first.objects);
        var objects = Once(take.objects);
        var before = earlier.ToDictionary(o => o.id);
        var now = objects.ToDictionary(o => o.id);
        foreach (var o in objects) {
            if (!before.TryGetValue(o.id, out var old)) { side.Transient.Add(o.id); continue; }
            var a = Props(old, o.e >= 0);
            var b = Props(o, o.e >= 0);
            var changed = a.Keys.Union(b.Keys).Where(k => !Same(k, a.GetValueOrDefault(k), b.GetValueOrDefault(k), false, true)).ToHashSet();
            if (changed.Count > 0) side.Changing[o.id] = changed;
        }

        foreach (var o in earlier) if (!now.ContainsKey(o.id)) side.Transient.Add(o.id);
        foreach (var k in first.settings.Keys.Union(take.settings.Keys))
            if (!Near(first.settings.GetValueOrDefault(k), take.settings.GetValueOrDefault(k), 0.01)) side.ChangingSettings.Add(k);

        var nodes = objects.Select(o => new Node { O = o, Name = EntityLive.RemoveCloneMarkers(o.n) }).ToList();
        for (var i = 0; i < nodes.Count; i++) {
            var p = nodes[i].O.p;
            if (p >= 0 && p != i && p < nodes.Count) {
                nodes[i].Parent = nodes[p];
                nodes[p].Children.Add(nodes[i]);
            } else side.Roots.Add(nodes[i]);
        }

        // one object per synced entity: the live copy, moved to the top under the entity's name; the other copy is left out with all below it
        var liveRole = EntityLive.LiveRole(take.sceneHost);
        void Detach(Node n) {
            if (n.Parent == null) side.Roots.Remove(n);
            else n.Parent.Children.Remove(n);
            n.Parent = null;
        }

        foreach (var group in nodes.Where(n => n.O.e >= 0).GroupBy(n => n.O.e).ToList()) {
            var live = group.OrderBy(n => EntityLive.Rank(n.O.hier, n.O.role, liveRole)).First();
            foreach (var other in group) if (other != live) Detach(other);
            Detach(live);
            live.Entity = true;
            live.Copy = live.O.role == "client";
            live.Name = $"entity:{live.O.type}#{live.O.e}";
            side.Roots.Add(live);
        }

        for (var i = 0; i < nodes.Count; i++) nodes[i].Index = i;
        return side;
    }

    // Pairing ----------------------------------------------------------------------------------------------------------

    /// <summary>The name in a path: an entity without its id, which differs from run to run.</summary>
    private static string Base(Node n) => n.Entity ? n.Name[..n.Name.LastIndexOf('#')] : n.Name;

    private static List<(Node? a, Node? b)> Pair(List<Node> a, List<Node> b) {
        var res = new List<(Node?, Node?)>();
        var others = b.GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var group in a.GroupBy(n => n.Name)) {
            var x = group.ToList();
            var y = others.GetValueOrDefault(group.Key) ?? new();
            others.Remove(group.Key);
            var usedA = new HashSet<Node>();
            var usedB = new HashSet<Node>();
            if (x.Count == 1 && y.Count == 1) res.Add((x[0], y[0]));
            else if (x.Count <= MaxGreedy && y.Count <= MaxGreedy) {
                // equal siblings (their order differs between games for spawned things): nearest first
                foreach (var (p, q, _) in x.SelectMany((p, i) => y.Select((q, j) =>
                             (p, q, cost: Math.Abs(p.O.x - q.O.x) + Math.Abs(p.O.y - q.O.y) + (p.O.self == q.O.self ? 0 : 0.5) + Math.Abs(i - j) * 0.001))).OrderBy(t => t.cost)) {
                    if (usedA.Contains(p) || usedB.Contains(q)) continue;
                    usedA.Add(p);
                    usedB.Add(q);
                    res.Add((p, q));
                }

                res.AddRange(x.Where(p => !usedA.Contains(p)).Select(p => ((Node?) p, (Node?) null)));
                res.AddRange(y.Where(q => !usedB.Contains(q)).Select(q => ((Node?) null, (Node?) q)));
            } else {
                var sx = x.OrderBy(n => n.O.x).ThenBy(n => n.O.y).ToList();
                var sy = y.OrderBy(n => n.O.x).ThenBy(n => n.O.y).ToList();
                for (var i = 0; i < Math.Max(sx.Count, sy.Count); i++) res.Add((i < sx.Count ? sx[i] : null, i < sy.Count ? sy[i] : null));
            }
        }

        res.AddRange(others.Values.SelectMany(l => l).Select(q => ((Node?) null, (Node?) q)));
        return res;
    }

    // Comparison -------------------------------------------------------------------------------------------------------

    private static int CategoryOf(string key) {
        if (key is "active" or "position" or "scale" or "particles" || key.StartsWith("renderer.", StringComparison.Ordinal) || key.StartsWith("fade", StringComparison.Ordinal)) return Visible;
        if (key.StartsWith("collider", StringComparison.Ordinal) || key.StartsWith("camlock", StringComparison.Ordinal)) return Colliders;
        if (key.StartsWith("fsm:", StringComparison.Ordinal) && !key.Contains(".var:")) return Fsm;
        return Rest;
    }

    private static IEnumerable<Node> Subtree(Node n) => new[] { n }.Concat(n.Children.SelectMany(Subtree));

    /// <summary>What a whole object is, for one that is switched or present in only one game.</summary>
    private static int ContentCategory(IEnumerable<Node> roots) {
        var best = Rest;
        foreach (var n in roots.SelectMany(Subtree)) {
            var c = n.O.c;
            if (c == null) continue;
            if (c.GetValueOrDefault("renderer.enabled") == "true" || c.GetValueOrDefault("particles") == "true" || c.ContainsKey("fade.alpha")) return Visible;
            if (c.Keys.Any(k => k.StartsWith("collider", StringComparison.Ordinal) || k.StartsWith("camlock", StringComparison.Ordinal))) best = Math.Min(best, Colliders);
            else if (c.Keys.Any(k => k.StartsWith("fsm:", StringComparison.Ordinal))) best = Math.Min(best, Fsm);
        }

        return best;
    }

    public static RoomResult Run(RoomSnapshot host1, RoomSnapshot host2, RoomSnapshot client1, RoomSnapshot client2) {
        var res = new RoomResult { Objects = host2.objects.Count };
        if (host2.scene != client2.scene) throw new InvalidDataException($"the games are in different scenes: {host2.scene} / {client2.scene}");
        if (host1.scene != host2.scene || client1.scene != client2.scene) throw new InvalidDataException("a game changed scene between its two takes");
        foreach (var (name, s) in new[] { ("host", host2), ("client", client2) }) {
            if (s.capped) res.Warnings.Add($"{name}: object list CAPPED at {s.objects.Count}: missing objects are not reliable");
            if (s.errors > 0) res.Warnings.Add($"{name}: {s.errors} object(s) could not be read");
            if (s.gameState != "PLAYING" && s.gameState != "") res.Warnings.Add($"{name}: game state {s.gameState}");
        }

        var away = Math.Max(Math.Abs(host2.heroX - client2.heroX), Math.Abs(host2.heroY - client2.heroY));
        if (away > 6) res.Warnings.Add($"the heroes are {N(away)} units apart: settings and camera locks that depend on where a hero stands may differ for that reason");

        var a = Build(host1, host2);
        var b = Build(client1, client2);
        res.Transient = a.Transient.Count + b.Transient.Count;

        foreach (var key in host2.settings.Keys.Union(client2.settings.Keys).OrderBy(k => k, StringComparer.Ordinal)) {
            if (a.ChangingSettings.Contains(key) || b.ChangingSettings.Contains(key)) { res.Changing++; continue; }
            var x = host2.settings.GetValueOrDefault(key);
            var y = client2.settings.GetValueOrDefault(key);
            // a mixer that was not told anything since the game started is unknown, not different
            if (key.StartsWith("music.snapshot.", StringComparison.Ordinal) && (x == null || y == null)) { res.UnknownSettings++; continue; }
            if (!Near(x, y, 0.02)) res.Entries.Add(new("settings", key, x, y, Settings));
        }

        var alone = new List<Lone>();
        // spawned copies both games have, by place in the tree: instance ids of the host's (made at runtime: negative, and lower the later)
        var spawned = new Dictionary<(string, string), List<int>>();
        // names of equal siblings are numbered in the host's order, so that the same object gets the same path in another run
        void Walk(List<Node> xs, List<Node> ys, string prefix, bool copy) {
            var pairs = Pair(xs, ys);
            var numbers = new Dictionary<(Node?, Node?), string>();
            foreach (var group in pairs.GroupBy(p => Base((p.a ?? p.b!)))) {
                var i = 0;
                foreach (var p in group.OrderBy(p => p.a == null ? 1 : 0).ThenBy(p => (p.a ?? p.b!).Entity ? (p.a ?? p.b!).O.e : (p.a ?? p.b!).Index))
                    numbers[p] = ++i > 1 ? $"{group.Key}[{i}]" : group.Key;
            }

            foreach (var pair in pairs) {
                var (x, y) = pair;
                var path = prefix + numbers[pair];
                var one = x ?? y!;
                res.Positions.TryAdd(path, (one.O.x, one.O.y));
                if (x == null || y == null) alone.Add(new(one, x != null, path, copy, prefix));
                else {
                    if (Spawned(x)) {
                        if (!spawned.TryGetValue((prefix, x.Name), out var ids)) spawned[(prefix, x.Name)] = ids = new();
                        ids.Add(x.O.id);
                    }

                    Compare(x, y, path, copy, false);
                }
            }
        }

        void Compare(Node x, Node y, string path, bool copy, bool elsewhere) {
            if (a.Transient.Contains(x.O.id) || b.Transient.Contains(y.O.id)) return;
            var entity = x.Entity || y.Entity;
            var onCopy = copy || x.Copy || y.Copy;
            var p = Props(x.O, entity);
            var q = Props(y.O, entity);
            var ca = a.Changing.GetValueOrDefault(x.O.id);
            var cb = b.Changing.GetValueOrDefault(y.O.id);
            var hidden = !x.O.hier && !y.O.hier;
            var undrawn = p.GetValueOrDefault("renderer.enabled") == "false" && q.GetValueOrDefault("renderer.enabled") == "false";
            bool? unperceived = null, bare = null;
            foreach (var key in p.Keys.Union(q.Keys).OrderBy(k => k, StringComparer.Ordinal)) {
                var u = p.GetValueOrDefault(key);
                var v = q.GetValueOrDefault(key);
                // hung somewhere else: local place and scale say nothing
                if (elsewhere && key is "position" or "scale") continue;
                if (Same(key, u, v, entity, false)) continue;
                if (ca?.Contains(key) == true || cb?.Contains(key) == true) { res.Changing++; continue; }
                var category = CategoryOf(key);
                if (hidden) category = Rest;
                else if (key == "active") category = ContentCategory([x, y]);
                else if (undrawn && key.StartsWith("renderer.", StringComparison.Ordinal)) category = Rest;
                // an FSM is judged by its own object; what switches or places the object also by everything below it
                var whole = !key.StartsWith("fsm:", StringComparison.Ordinal);
                var quiet = whole ? unperceived ??= !Perceived(x) && !Perceived(y) : bare ??= !Perceived(x, false) && !Perceived(y, false);
                var entry = new RoomDiffEntry(path, key, u, v, category) { Unperceived = quiet };
                var noise = onCopy && key.StartsWith("fsm:", StringComparison.Ordinal) ? "synced copy: its FSMs are off, the host drives it"
                    : hidden && Unseen(key) ? "looks of an object that is off in both games"
                    : key == "renderer.sprite" && OtherFrame(u, v) ? "another frame or instance of the same picture"
                    : key == "position" && ParticleHolder(x) && ParticleHolder(y) ? "place of a particle emitter holder (follows the view)"
                    : null;
                if (noise != null) res.Noise.Add(entry with { Note = noise });
                else res.Entries.Add(entry);
            }

            Walk(x.Children, y.Children, path + "/", onCopy);
        }

        Walk(a.Roots, b.Roots, "", false);

        // the same object hung elsewhere in the other game (let go of its parent): same name at the same place
        for (var again = true; again;) {
            again = false;
            var others = alone.Where(l => !l.Host).GroupBy(l => l.Node.Name).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var h in alone.Where(l => l.Host).ToList()) {
                if (!others.TryGetValue(h.Node.Name, out var list)) continue;
                var c = list.FirstOrDefault(l => Math.Abs(l.Node.O.x - h.Node.O.x) <= 0.2 && Math.Abs(l.Node.O.y - h.Node.O.y) <= 0.2);
                if (c == null) continue;
                list.Remove(c);
                alone.Remove(h);
                alone.Remove(c);
                Compare(h.Node, c.Node, h.Path, h.Copy || c.Copy, true);
                again = true;
            }
        }

        // a pooled object's counterpart may hang anywhere in the other game, also inside something only that game has
        static IEnumerable<Node> Below(Node n) => n.Children.SelectMany(Subtree);
        foreach (var h in alone.Where(l => l.Node.O.pool == true).ToList()) {
            var found = alone.Where(l => l.Host != h.Host).SelectMany(l => Below(l.Node))
                .FirstOrDefault(n => n.Name == h.Node.Name && Math.Abs(n.O.x - h.Node.O.x) <= 0.2 && Math.Abs(n.O.y - h.Node.O.y) <= 0.2);
            if (found == null) continue;
            found.Parent!.Children.Remove(found);
            found.Parent = null;
            alone.Remove(h);
            Compare(h.Host ? h.Node : found, h.Host ? found : h.Node, h.Path, h.Copy, true);
        }

        foreach (var (one, onHost, path, _, prefix) in alone) {
            if ((onHost ? a : b).Transient.Contains(one.O.id)) continue;
            var category = one.O.hier ? ContentCategory([one]) : Rest;
            var entry = new RoomDiffEntry(path, "exists", onHost ? "yes" : "no", onHost ? "no" : "yes", category) { Objects = Subtree(one).Count(), Unperceived = !Perceived(one) };
            // an effect the host made before the other game was there: newer copies of it are in both games, only older ones are missing, and it cannot touch anybody
            var leftover = onHost && Spawned(one) && spawned.TryGetValue((prefix, one.Name), out var both) && both.All(id => id < one.O.id) && !Subtree(one).Any(Touches);
            var noise = leftover ? "a spawned effect from before the client entered, nothing solid or audible on it (newer ones are in both games)"
                : !one.O.hier ? "only one game has it, switched off (a spare)"
                : Subtree(one).All(Bare) ? "only one game has it, nothing on it to see or hear (a helper)"
                : null;
            if (noise != null) res.Noise.Add(entry with { Note = noise });
            else res.Entries.Add(entry);
        }

        res.Findings = Group(res.Entries, res);
        return res;
    }

    private sealed record Lone(Node Node, bool Host, string Path, bool Copy, string Prefix);

    // a pooled object's id says when the pool made it, not when it was used
    private static bool Spawned(Node n) => !n.Entity && n.O.pool != true && n.O.id < 0 && n.O.n.EndsWith("(Clone)", StringComparison.Ordinal);

    private static double Number(string? s, double otherwise) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : otherwise;

    /// <summary>A switched-on collider or a playing sound.</summary>
    private static bool Touches(Node n) => n.O.hier && n.O.c is { } c && c.Any(k =>
        k.Key.StartsWith("collider", StringComparison.Ordinal) && k.Key.EndsWith(".enabled", StringComparison.Ordinal) && k.Value == "true" ||
        k.Key.StartsWith("audio", StringComparison.Ordinal) && k.Value != "off");

    /// <summary>Something here or below can be seen (drawn and not faded out, or particles), heard, or bumped into (a collider that is not a trigger).</summary>
    private static bool Perceived(Node root, bool below = true) {
        var fade = 1.0;
        for (var p = root.Parent; p != null; p = p.Parent) fade *= Number(p.O.c?.GetValueOrDefault("fade.alpha"), 1);

        bool Look(Node n, double alpha) {
            if (n.O.c is { } c) {
                alpha *= Number(c.GetValueOrDefault("fade.alpha"), 1);
                if (n.O.hier) {
                    if (c.GetValueOrDefault("particles") == "true") return true;
                    // a particle renderer has neither: only its playing system counts
                    if (c.GetValueOrDefault("renderer.enabled") == "true" && !c.ContainsKey("particles") && alpha > 0.05 && Number(c.GetValueOrDefault("renderer.alpha"), 1) > 0.05) return true;
                    if (c.Any(k => k.Key.StartsWith("audio", StringComparison.Ordinal) && k.Value != "off")) return true;
                    if (c.Any(k => k.Key.StartsWith("collider", StringComparison.Ordinal) && k.Key.EndsWith(".enabled", StringComparison.Ordinal) && k.Value == "true" &&
                                   c.GetValueOrDefault(k.Key[..^".enabled".Length] + ".trigger") != "true")) return true;
                }
            }

            return below && n.Children.Any(x => Look(x, alpha));
        }

        return Look(root, fade);
    }

    private static bool Unseen(string key) => key is "position" or "scale" || key.StartsWith("renderer.", StringComparison.Ordinal) || key.StartsWith("anim.", StringComparison.Ordinal);

    /// <summary>"walk0003" / "walk0007", or a generated texture "LightBlurredBackground2059428" / "...1800950".</summary>
    private static bool OtherFrame(string? u, string? v) {
        if (string.IsNullOrEmpty(u) || string.IsNullOrEmpty(v)) return false;
        var x = u.TrimEnd("0123456789".ToCharArray());
        return x.Length > 0 && x.Length < u.Length && x == v.TrimEnd("0123456789".ToCharArray()) && v.Length > x.Length;
    }

    private static bool Bare(Node n) => n.O.c == null || n.O.c.All(k => k.Key.StartsWith("audio", StringComparison.Ordinal) && k.Value == "off");

    /// <summary>Nothing drawn but particles, here and below, and at least one emitter.</summary>
    private static bool ParticleHolder(Node n) {
        var all = Subtree(n).Where(x => x.O.c != null).ToList();
        return all.Any(x => x.O.c!.ContainsKey("particles")) &&
               all.All(x => x.O.c!.Keys.All(k => k is "particles" or "renderer.enabled" || k.StartsWith("audio", StringComparison.Ordinal)));
    }

    /// <summary>Splits off what differs in the baseline (both in the room from the start) too: the second player's room is wrong either way. Variables and animations match by name, the rest only with equal values.</summary>
    public static void ApplyBaseline(RoomResult res, RoomResult baseline) {
        var known = baseline.Entries.ToLookup(e => (e.Path, e.Key));
        var late = new List<RoomDiffEntry>();
        var usual = new List<RoomDiffEntry>();
        foreach (var e in res.Entries) {
            var before = known[(e.Path, e.Key)].ToList();
            if (before.Count == 0) late.Add(e);
            else if (e.Category == Rest || before.Any(k => Near(k.Host, e.Host, 0.1, 0.02) && Near(k.Client, e.Client, 0.1, 0.02))) usual.Add(e);
            else late.Add(e with { Note = $"differs from the start too, with other values ({before[0].Host} / {before[0].Client})" });
        }

        res.Findings = Group(late, res);
        res.WheneverSecond = Group(usual, res);
    }

    private static bool Spreads(string key) => key is "active" or "exists" or "scale" or "fade.alpha" or "fade2.alpha";

    private static List<RoomFinding> Group(List<RoomDiffEntry> entries, RoomResult res) {
        var owners = entries.Where(e => e.Path != "settings" && Spreads(e.Key)).Select(e => e.Path).ToHashSet();
        string Owner(string path) {
            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                if (owners.Contains(path[..i])) return path[..i];
            return path;
        }

        // what an intro left behind is one line, as long as nothing of it can be seen, heard or bumped into on either side
        bool Leftover(RoomDiffEntry e) => e.Unperceived && e.Path != "settings" && IntroPath.IsMatch(e.Path);
        var intro = entries.Where(Leftover).OrderBy(e => e.Path, StringComparer.Ordinal).ToList();

        var found = entries.Where(e => !Leftover(e)).GroupBy(e => Owner(e.Path)).Select(g => {
            var at = res.Positions.GetValueOrDefault(g.Key);
            var diffs = g.OrderBy(e => e.Path == g.Key ? 0 : 1).ThenBy(e => e.Category).ToList();
            return new RoomFinding(g.Key, g.Min(e => e.Category), diffs) { X = at.x, Y = at.y };
        }).ToList();

        // many equal siblings that only one game has (spawned or pooled things) are one finding
        var merged = found.Where(f => f.Diffs is [{ Key: "exists" }]).GroupBy(f => (Strip(f.Path), f.Category, f.Diffs[0].Host)).Where(g => g.Count() > 1).ToList();
        foreach (var g in merged) {
            foreach (var f in g) found.Remove(f);
            var first = g.First();
            found.Add(first with { Path = g.Key.Item1, Count = g.Count() });
        }

        if (intro.Count > 0) found.Add(new RoomFinding(IntroLeftovers, Rest, intro));
        return found.OrderBy(f => f.Category).ThenByDescending(f => f.Diffs.Sum(d => d.Objects) * f.Count).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    public const string IntroLeftovers = "intro leftovers";
    private static readonly System.Text.RegularExpressions.Regex IntroPath = new("intro|title|emerge", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string Strip(string path) => path.EndsWith(']') && path.LastIndexOf('[') is var i && i > 0 ? path[..i] : path;
}
