// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.AnimationWindow;

internal enum PlayMode { Once, Loop, Hold }

/// <summary>
/// Shows clips and sequences of the animation window on the own hero. It draws the frames itself, so that no event of a
/// clip reaches the game's scripts. While it holds her she cannot be hurt; whatever ends that goes through
/// <see cref="Release"/>.
/// </summary>
internal class AnimationPlayer {
    private readonly Action<string, JObject> _note;
    private readonly object _unhurt = new();
    private readonly List<GameObject> _made = [];

    public PlayMode Mode = PlayMode.Once;
    public float Speed = 1f;
    public bool Float;
    public bool Paused;
    public bool LoopSequence;

    /// <summary>The clip being shown, null without one.</summary>
    public AnimationEntry? Entry { get; private set; }

    public int Frame { get; private set; }

    /// <summary>The clip the window last started on her animator: not one she played by herself.</summary>
    public tk2dSpriteAnimationClip? Own { get; private set; }

    /// <summary>The step of a running sequence, -1 without one.</summary>
    public int Step { get; private set; } = -1;

    /// <summary>Why the last wish was refused or what ended the last show.</summary>
    public string Said = "";

    private List<SequenceStep> _steps = [];
    private Func<string, AnimationEntry?> _find = _ => null;
    private GameObject? _effect;
    private bool _held, _dark, _owesControl, _floating;
    private float _time, _stepTime;
    private int _health;
    private string _scene = "";
    private object? _fight;

    /// <param name="note">Writes an event for the harness.</param>
    public AnimationPlayer(Action<string, JObject> note) => _note = note;

    public bool Holding => _held;
    public bool Busy => _held || Step >= 0 || _effect != null;

    /// <summary>Why she is not to be taken over now, null where she may.</summary>
    private string? Refusal(HeroController? hero) {
        if (hero == null) return "No hero in a world.";
        if (hero.cState.dead || hero.cState.hazardDeath) return "Not while dead.";
        if (ModBridge.WhyNot() is { } why) return why;
        if (_held) return null;
        if (PlayerData.instance.atBench) return "Not on a bench.";

        var game = global::GameManager.instance;
        if (game.isPaused || game.IsInSceneTransition || hero.controlReqlinquished || !hero.acceptingInput) {
            return "Not during a cutscene, a pause or a room change.";
        }

        return !Float && !hero.cState.onGround &&
               !Physics2D.Raycast(hero.transform.position, Vector2.down, 40f, 1 << 8)
            ? "No ground below. Use Float."
            : null;
    }

    private bool Begin() {
        var hero = HeroController.SilentInstance;
        if (Refusal(hero) is { } refused) {
            Release("refused");
            Said = refused;
            return false;
        }

        Said = "";
        _scene = SceneName;
        _fight = ModBridge.FightPhase;
        return true;
    }

    /// <summary>Show one clip, a hero's on her, an effect's beside what she does.</summary>
    public void Play(AnimationEntry entry) {
        Step = -1;
        if (!Begin()) return;

        Show(entry, Speed);
        _time = 0f;
        Paused = false;
        _note("anim_play", new JObject { ["clip"] = entry.Key });
    }

    public void PlaySequence(List<SequenceStep> steps, Func<string, AnimationEntry?> find) {
        Release("another");
        if (steps.Count == 0 || !Begin()) return;

        _steps = steps;
        _find = find;
        Hold(HeroController.instance);
        StartStep(0);
        _note("anim_sequence", new JObject { ["steps"] = steps.Count });
    }

    private void Hold(HeroController hero) {
        if (!_held) {
            _held = true;
            _health = PlayerData.instance.health;
            HeroInvincibilitySource.Add(_unhurt);
            hero.RelinquishControl();
            hero.StopAnimationControl();
            hero.CancelAttack();
            EventRegister.SendEvent(EventRegisterEvents.FsmCancel);
            hero.GetComponent<Rigidbody2D>().linearVelocity = Vector2.zero;
        }

        if (_floating == Float) return;

        _floating = Float;
        hero.AffectedByGravity(!Float);
        if (Float) hero.GetComponent<Rigidbody2D>().linearVelocity = Vector2.zero;
    }

    private void Show(AnimationEntry entry, float speed) {
        var hero = HeroController.instance;
        if (_effect != null) Object.Destroy(_effect);
        _effect = null;
        Entry = entry;
        Frame = 0;

        if (entry.Effect == null) {
            Hold(hero);
            Tell(hero, entry);
            Draw(entry, 0);
            return;
        }

        var source = entry.Effect.transform;
        var frame = entry.Clip.frames[0];
        _effect = new GameObject("SSMP Animation Effect");
        _effect.transform.position = hero.transform.position + (source.position - hero.transform.position) +
                                     new Vector3(0f, 0f, -0.001f);
        _effect.transform.localScale = source.lossyScale;
        tk2dSprite.AddComponent(_effect, frame.spriteCollection, frame.spriteId);
    }

    /// <summary>
    /// Let the others see it through the sync that is there: the clip is started once with nobody of the game's
    /// scripts listening. Not attacks: their copies of an attack could hurt.
    /// </summary>
    private void Tell(HeroController hero, AnimationEntry entry) {
        // "Enter" would stop her animations from being sent until the next room, and a death leaves things behind
        var name = entry.Name;
        if (entry.Groups.Contains("attacks") || name == "Enter" || name.Contains("Death") ||
            name.Contains("Harpoon") || name.Contains("Sphere") || name.Contains("Spear")) {
            return;
        }

        var animator = hero.GetComponent<tk2dSpriteAnimator>();
        var events = animator.AnimationEventTriggered;
        var completed = animator.AnimationCompleted;
        animator.AnimationEventTriggered = null;
        animator.AnimationCompleted = null;
        try {
            animator.Stop();
            animator.Play(entry.Clip);
            Own = entry.Clip;
        } finally {
            animator.Stop();
            animator.AnimationEventTriggered = events;
            animator.AnimationCompleted = completed;
        }
    }

    private void Draw(AnimationEntry entry, int index) {
        var frames = entry.Clip.frames;
        Frame = Mathf.Clamp(index, 0, frames.Length - 1);
        var frame = frames[Frame];
        if (entry.Effect != null) {
            if (_effect != null) _effect.GetComponent<tk2dSprite>().SetSprite(frame.spriteCollection, frame.spriteId);
            return;
        }

        var animator = HeroController.instance.GetComponent<tk2dSpriteAnimator>();
        animator.Stop();
        animator.Sprite.SetSprite(frame.spriteCollection, frame.spriteId);
    }

    public void Seek(int frame) {
        if (Entry is not { } entry || !Busy || Step >= 0) return;

        Paused = true;
        _time = frame / Mathf.Max(0.01f, entry.Clip.fps);
        Draw(entry, frame);
    }

    public void Turn(bool right) {
        var hero = HeroController.SilentInstance;
        if (hero == null || !_held) return;

        if (right) hero.FaceRight();
        else hero.FaceLeft();
    }

    /// <summary>Once a frame, after the animators.</summary>
    public void Tick() {
        var hero = HeroController.SilentInstance;
        if (_owesControl && hero != null && !hero.cState.transitioning) {
            _owesControl = false;
            if (!IsOthers(hero)) {
                Guarded(hero.RegainControl);
                Guarded(hero.AcceptInput);
            }
        }

        if (!Busy) return;

        try {
            if (WhyStop(hero) is { } why) {
                Release(why);
                Said = $"Stopped: {why}.";
                return;
            }

            if (_held) Hold(hero!);
            if (Step >= 0) AdvanceSequence();
            else AdvanceClip();
        } catch (Exception e) {
            Debug.LogError($"Playing an animation failed:\n{e}");
            Release("error");
        }
    }

    private string? WhyStop(HeroController? hero) {
        if (hero == null) return "no hero";
        if (global::GameManager.instance.IsMenuScene()) return "menu";
        if (global::GameManager.instance.isPaused) return "pause";
        if (SceneName != _scene || hero.cState.transitioning) return "room change";
        if (hero.cState.dead || hero.cState.hazardDeath) return "death";
        if (IsOthers(hero)) return "down";
        if (!Equals(_fight, ModBridge.FightPhase)) return "boss fight";
        if (_held && PlayerData.instance.health < _health) return "damage";
        return ModBridge.WhyNot();
    }

    private bool IsOthers(HeroController hero) => hero.cState.dead || ModBridge.Down || ModBridge.Watching;

    private static string SceneName => SceneManager.GetActiveScene().name;

    private void AdvanceClip() {
        if (Entry is not { } entry) return;

        var clip = entry.Clip;
        var count = clip.frames.Length;
        if (!Paused) _time += Time.deltaTime * Speed;
        var frame = Paused ? Frame : (int) (_time * clip.fps);
        if (frame >= count) {
            switch (Mode) {
                case PlayMode.Loop:
                    var start = clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection
                        ? Mathf.Clamp(clip.loopStart, 0, count - 1)
                        : 0;
                    frame = start + (frame - start) % (count - start);
                    break;
                case PlayMode.Hold:
                    frame = count - 1;
                    break;
                default:
                    Release("done");
                    return;
            }
        }

        Draw(entry, frame);
    }

    private static void Fade(Color color, float seconds) =>
        Guarded(() => ScreenFaderUtils.Fade(ScreenFaderUtils.GetColour(), color, seconds));

    #region Sequence

    /// <summary>How long a step takes, in seconds.</summary>
    public static float Length(SequenceStep step, AnimationEntry? entry) {
        if (step.Kind != SequenceKind.Clip) return step.Seconds;
        if (entry == null) return 0f;

        var (from, to) = Range(step, entry);
        return (to - from + 1) / Mathf.Max(0.01f, entry.Clip.fps * step.Speed) + step.Seconds;
    }

    private static (int From, int To) Range(SequenceStep step, AnimationEntry entry) {
        var last = entry.Clip.frames.Length - 1;
        var from = Mathf.Clamp(step.From, 0, last);
        return (from, Mathf.Clamp(step.To, from, last));
    }

    private void StartStep(int index) {
        Step = index;
        _stepTime = 0f;
        var step = _steps[index];
        var hero = HeroController.instance;
        var cocoon = hero.transform.position + new Vector3(hero.cState.facingRight ? 2.5f : -2.5f, 0.5f, 0f);
        switch (step.Kind) {
            case SequenceKind.Clip:
                if (_find(step.Key) is { } entry) {
                    Show(entry, step.Speed);
                    Draw(entry, Range(step, entry).From);
                }

                break;
            case SequenceKind.BlackOut:
                _dark = true;
                Fade(Color.black, step.Seconds);
                break;
            case SequenceKind.BlackIn:
                _dark = false;
                Fade(new Color(0f, 0f, 0f, 0f), step.Seconds);
                break;
            case SequenceKind.CocoonBreaks:
                ModBridge.CocoonBreaks(cocoon);
                break;
            case SequenceKind.ShadowGlows:
            case SequenceKind.ThreadsFly:
                var made = ModBridge.Take(
                    cocoon, hero.transform, step.Kind == SequenceKind.ShadowGlows ? "Glow" : "Threads"
                );
                if (made != null) _made.Add(made);
                break;
        }
    }

    private void AdvanceSequence() {
        var step = _steps[Step];
        var entry = step.Kind == SequenceKind.Clip ? _find(step.Key) : null;
        _stepTime += Time.deltaTime;
        if (entry != null) {
            var (from, to) = Range(step, entry);
            Draw(entry, Mathf.Min(to, from + (int) (_stepTime * entry.Clip.fps * step.Speed)));
        }

        if (_stepTime < Length(step, entry)) return;

        if (Step + 1 < _steps.Count) {
            StartStep(Step + 1);
        } else if (LoopSequence) {
            if (_dark) {
                _dark = false;
                Fade(new Color(0f, 0f, 0f, 0f), 0.2f);
            }

            StartStep(0);
        } else {
            Release("done");
        }
    }

    #endregion

    /// <summary>Give everything back. Safe at any time.</summary>
    public void Release(string why) {
        Step = -1;
        Paused = false;
        if (_effect != null) Guarded(() => Object.Destroy(_effect));
        _effect = null;
        // What a sequence showed to its end fades out by itself
        if (why != "done") {
            foreach (var made in _made.Where(m => m != null)) Guarded(() => Object.Destroy(made));
        }

        _made.Clear();
        if (_dark) {
            _dark = false;
            Guarded(() => Fade(new Color(0f, 0f, 0f, 0f), 0.2f));
        }

        if (!_held) return;

        _held = false;
        _note("anim_end", new JObject { ["why"] = why });
        Guarded(() => HeroInvincibilitySource.Remove(_unhurt));
        var floating = _floating;
        _floating = false;
        var hero = HeroController.SilentInstance;
        if (hero == null || IsOthers(hero)) return;

        if (floating) Guarded(() => hero.AffectedByGravity(true));
        // The frames were drawn past her animator: with the same clip as before it would stand still on the last one
        Guarded(() => {
            var animator = hero.GetComponent<tk2dSpriteAnimator>();
            if (animator == null || animator.CurrentClip is not { } clip) return;

            // Not the shown one again, its events would reach the game now
            if (clip == Own) clip = hero.GetComponent<HeroAnimationController>().GetClip("Idle") ?? clip;
            animator.PlayFromFrame(clip, 0);
        });
        Guarded(hero.StartAnimationControl);
        if (hero.cState.transitioning) _owesControl = true;
        else {
            Guarded(hero.RegainControl);
            Guarded(hero.AcceptInput);
        }
    }

    private static void Guarded(Action action) {
        try {
            action();
        } catch (Exception e) {
            Debug.LogError($"Could not give back after an animation:\n{e}");
        }
    }
}
