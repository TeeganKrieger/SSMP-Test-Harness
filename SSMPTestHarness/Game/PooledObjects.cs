using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// The pool's objects that are in use in DontDestroyOnLoad: the game spawns them there for the scene host, while the other game's copies are in the room's scene.
/// Only what is drawn or collides; nothing under the hero, the cameras, the HUD or a manager (their parent is neither none nor the pool), no sounds.
/// </summary>
internal static class PooledObjects {
    private const int UiLayer = 5;

    public static IEnumerable<Transform> InUse() {
        var pool = Object.FindFirstObjectByType<ObjectPool>(FindObjectsInactive.Include);
        if (pool == null || AccessTools.Field(typeof(ObjectPool), "spawnedObjects")?.GetValue(pool) is not Dictionary<GameObject, GameObject> spawned)
            return Enumerable.Empty<Transform>();
        return spawned.Keys.Where(go => go != null && go.activeInHierarchy && go.scene.name == "DontDestroyOnLoad" && go.layer != UiLayer &&
                                        (go.transform.parent == null || go.transform.parent == pool.transform) && DrawnOrCollides(go))
            .Select(go => go.transform).OrderBy(t => t.name, System.StringComparer.Ordinal).ThenBy(t => t.position.x).ToList();
    }

    private static bool DrawnOrCollides(GameObject go) =>
        go.GetComponentsInChildren<Collider2D>(false).Any(c => c.enabled) || go.GetComponentsInChildren<Renderer>(false).Any(r => r.enabled &&
            (r is ParticleSystemRenderer ? r.TryGetComponent<ParticleSystem>(out var ps) && (ps.isPlaying || ps.particleCount > 0)
                : r is SpriteRenderer s ? s.sprite != null && s.color.a > 0f
                : !r.TryGetComponent<tk2dBaseSprite>(out var tk) || tk.color.a > 0f));
}
