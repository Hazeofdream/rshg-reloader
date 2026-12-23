using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using EFT.InventoryLogic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;
using FirearmController = EFT.Player.FirearmController;
using IdleOperation = EFT.Player.FirearmController.Idling;
using SingleBarrelReloadOperation = EFT.Player.FirearmController.ReloadSingleBarrelOperation;

namespace RshgReloader
{
    /// <summary>
    /// Why reloading a rocket launcher (RShG-2) bricks the hands:
    ///
    /// The RShG-2 is ReloadMode "OnlyBarrel" with a single chamber, so a reload runs
    /// <see cref="SingleBarrelReloadOperation"/>. Its Start() moves the rocket into the chamber
    /// (inventory side), then fires the animator "Reload" trigger and waits for the animation
    /// events OnShellEjectEvent / OnAddAmmoInChamber. Only OnAddAmmoInChamber hands control back
    /// to the idle operation. The rocket launcher's animator has no reload clip, so those events
    /// never arrive, and the controller stays in the reload operation forever: no firing, aiming,
    /// swapping, etc.
    ///
    /// The fix: when that operation starts on a rocket launcher, play a stand-in animation
    /// (holster off-screen, then deploy "a fresh one") and then call the operation's own
    /// FastForward(), which runs exactly the steps the missing animation events would have run.
    ///
    /// SPT 5 runs the game on IL2CPP, so game objects reach this code as interop wrappers: their
    /// runtime type is checked with TryCast (C#'s is/as only sees the declared type), and they are
    /// told apart by native pointer (the same object can come wrapped in a different wrapper each time).
    /// </summary>
    [BepInPlugin("com.haze.rshgreloader", "RShG Reloader", "2.0.0")]
    [BepInDependency("com.sptushonka.core", BepInDependency.DependencyFlags.HardDependency)]
    public class Plugin : BasePlugin
    {
        public enum EReloadAnimation
        {
            /// <summary>Holster the launcher off-screen, then draw it again (a "new" tube).</summary>
            Holster,
            /// <summary>Lower the launcher into the inventory pose, then raise it.</summary>
            Lower,
            /// <summary>No animation (the reload still takes <see cref="ReloadTime"/>).</summary>
            None
        }

        /// <summary>Total reload duration, in seconds.</summary>
        private const float ReloadTime = 4f;
        /// <summary>Seconds after a reload finishes before the launcher can be fired.</summary>
        private const float PostReloadFireDelay = 0.2f;

        internal static new ManualLogSource Log;
        internal static ConfigEntry<EReloadAnimation> Animation;

        public override void Load()
        {
            Log = base.Log;

            Animation = Config.Bind("Reload", "Animation", EReloadAnimation.Holster,
                "Stand-in animation for rocket launcher reloads. If the launcher ever stays invisible after a reload, switch to Lower.");

            Enable(new SingleBarrelReloadStartPatch());
            Enable(new PostReloadFireDelayPatch());
            ModulePatch.Summarise("RShG Reloader");
        }

        /// <summary>Enables a patch; one that cannot be applied is logged (by ModulePatch) and the rest still go on.</summary>
        private static void Enable(ModulePatch patch)
        {
            try
            {
                patch.Enable();
            }
            catch (Exception)
            {
                // ModulePatch has logged the reason and counts it in Summarise.
            }
        }

        /// <summary>The object as a T, judged by its runtime type in the game, or null when it is not one.</summary>
        private static T As<T>(Il2CppObjectBase value) where T : Il2CppObjectBase
        {
            return value != null && value.Pointer != IntPtr.Zero ? value.TryCast<T>() : null;
        }

        /// <summary>Whether two wrappers stand for the same game object.</summary>
        private static bool SameObject(Il2CppObjectBase a, Il2CppObjectBase b)
        {
            return a != null && b != null && a.Pointer != IntPtr.Zero && a.Pointer == b.Pointer;
        }

        /// <summary>
        /// The run currently owning each reload operation, by the operation's native pointer. Operation objects are
        /// pooled and reused, so an older run's coroutine must notice that a newer run has taken its operation over.
        /// </summary>
        private static readonly Dictionary<IntPtr, int> RunIds = new Dictionary<IntPtr, int>();
        private static int _lastRunId;

        private sealed class SingleBarrelReloadStartPatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                AccessTools.DeclaredMethod(typeof(SingleBarrelReloadOperation), nameof(SingleBarrelReloadOperation.Start));

            [PatchPostfix]
            private static void Postfix(SingleBarrelReloadOperation __instance)
            {
                try
                {
                    if (As<RocketLauncher>(__instance.Weapon) == null)
                        return;

                    var fc = __instance.Controller;
                    if (fc == null)
                        return;

                    var runId = ++_lastRunId;
                    RunIds[__instance.Pointer] = runId;
                    fc.StartCoroutine(ReloadRoutine(__instance, fc, runId).ToIl2Cpp());
                }
                catch (Exception e)
                {
                    Log.LogError($"Failed to start rocket launcher reload: {e}");
                }
            }
        }

        /// <summary>Time.time until which each controller's trigger is held back after a reload, by its native pointer.</summary>
        private static readonly Dictionary<IntPtr, float> FireBlockedUntil = new Dictionary<IntPtr, float>();

        /// <summary>Ignores trigger presses on a rocket launcher until the post-reload delay has passed.</summary>
        private sealed class PostReloadFireDelayPatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                AccessTools.DeclaredMethod(typeof(IdleOperation), nameof(IdleOperation.SetTriggerPressed));

            [PatchPrefix]
            private static bool Prefix(IdleOperation __instance, bool pressed)
            {
                if (!pressed || FireBlockedUntil.Count == 0 || As<RocketLauncher>(__instance.Weapon) == null)
                    return true;

                var fc = __instance.Controller;
                if (fc == null || !FireBlockedUntil.TryGetValue(fc.Pointer, out var until))
                    return true;
                if (Time.time < until)
                    return false;

                FireBlockedUntil.Remove(fc.Pointer);
                return true;
            }
        }

        /// <summary>True while this exact reload run is still the controller's active operation.</summary>
        private static bool IsStillReloading(SingleBarrelReloadOperation op, FirearmController fc, int runId)
        {
            return fc != null
                && SameObject(fc.CurrentOperation, op)
                && RunIds.TryGetValue(op.Pointer, out var current) && current == runId;
        }

        private static IEnumerator ReloadRoutine(SingleBarrelReloadOperation op, FirearmController fc, int runId)
        {
            var animator = op.FirearmsAnimator;
            var mode = Animation.Value;

            var animate = animator != null && mode != EReloadAnimation.None;
            var handsAnimator = animate ? animator.Animator : null;
            var originalSpeed = handsAnimator?.speed ?? 1f;

            var reloadEnd = Time.time + ReloadTime;
            var lengthsKey = $"{op.Weapon.TemplateId}:{mode}";
            NaturalClipLengths.TryGetValue(lengthsKey, out var known);

            // "Out" = holster (or lower), "In" = draw (or raise).
            var outClip = new ClipPhase();
            var inClip = new ClipPhase();

            // The reload time is split between the two clips in proportion to their natural lengths,
            // so both end up playing at the same speed. Until a clip has been measured, fall back to
            // what earlier reloads measured, and with no information at all assume they're equal.
            outClip.Deadline = () =>
            {
                var outLength = outClip.NaturalLength > 0f ? outClip.NaturalLength : known.Out;
                var inLength = known.In > 0f ? known.In : outLength;
                var outShare = outLength > 0f ? outLength / (outLength + inLength) : 0.5f;
                return reloadEnd - ReloadTime * (1f - outShare);
            };
            outClip.StopWhenClipEnds = true;
            inClip.Deadline = () => reloadEnd;

            try
            {
                if (animate && mode == EReloadAnimation.Holster)
                {
                    // Same calls the game's own hide/draw operations make. Events these clips emit
                    // while the reload operation is active are ignored by it (trace-logged only).
                    animator.SetActiveParam(false, true);
                }
                else if (animate)
                {
                    animator.SetInventory(true);
                }

                yield return PlayClipPhase(handsAnimator, originalSpeed, outClip, op, fc, runId);
                if (!IsStillReloading(op, fc, runId))
                    yield break;

                PutRoundInWeapon(op);
                if (animate && mode == EReloadAnimation.Holster)
                    animator.SetActiveParam(true, true);
                else if (animate)
                    animator.SetInventory(fc.InventoryOpened);

                yield return PlayClipPhase(handsAnimator, originalSpeed, inClip, op, fc, runId);

                // If the game already finished/cancelled this reload (e.g. weapon swap), it handled cleanup.
                if (!IsStillReloading(op, fc, runId))
                    yield break;

                // Remember the measured lengths so the next reload splits the time exactly.
                NaturalClipLengths[lengthsKey] = new ClipLengths
                {
                    Out = outClip.NaturalLength > 0f ? outClip.NaturalLength : known.Out,
                    In = inClip.NaturalLength > 0f ? inClip.NaturalLength : known.In
                };

                FireBlockedUntil[fc.Pointer] = Time.time + PostReloadFireDelay;
                FinishReload(op, fc);
            }
            finally
            {
                // This run is over: forget it, unless a newer run already owns the operation.
                if (RunIds.TryGetValue(op.Pointer, out var current) && current == runId)
                    RunIds.Remove(op.Pointer);

                // Never leave the hands animator sped up or slowed down, even if the reload was interrupted.
                RestoreSpeed(handsAnimator, originalSpeed);
            }
        }

        /// <summary>Sets the hands animator back to its own speed; it may already be gone if the hands were swapped.</summary>
        private static void RestoreSpeed(IAnimator handsAnimator, float originalSpeed)
        {
            if (handsAnimator == null)
                return;
            try
            {
                handsAnimator.speed = originalSpeed;
            }
            catch (Exception e)
            {
                Log.LogWarning($"Could not restore the hands animator speed: {e.Message}");
            }
        }

        /// <summary>Hands animator layer that holds the weapon states (the game checks IDLE on this layer too).</summary>
        private const int HandsLayer = 1;

        /// <summary>Natural (speed 1) clip lengths in seconds, as measured during earlier reloads.</summary>
        private struct ClipLengths
        {
            public float Out;
            public float In;
        }

        /// <summary>Measured clip lengths per weapon template and animation mode.</summary>
        private static readonly Dictionary<string, ClipLengths> NaturalClipLengths = new Dictionary<string, ClipLengths>();

        /// <summary>One half of the reload animation: its deadline and what was learned while playing it.</summary>
        private sealed class ClipPhase
        {
            /// <summary>Time.time by which the clip should finish; re-evaluated every frame.</summary>
            public Func<float> Deadline;
            /// <summary>End the phase as soon as the clip finishes instead of waiting for the deadline.</summary>
            public bool StopWhenClipEnds;
            /// <summary>Measured natural length of the clip in seconds, or 0 if not measured yet.</summary>
            public float NaturalLength;
        }

        /// <summary>
        /// Plays one phase while scaling the hands animator's speed so the clip that just started
        /// finishes at the phase's deadline. Clip lengths aren't known up front, so each frame this
        /// measures how fast the clip actually progresses, derives its natural length from that, and
        /// corrects the speed toward the rate needed to end on time.
        /// </summary>
        private static IEnumerator PlayClipPhase(IAnimator handsAnimator, float originalSpeed, ClipPhase phase,
            SingleBarrelReloadOperation op, FirearmController fc, int runId)
        {
            var multiplier = 1f;
            var lastStateHash = 0;
            var lastProgress = -1f;
            var lastTime = 0f;
            var clipSeen = false;

            while (Time.time < phase.Deadline())
            {
                yield return null;
                if (!IsStillReloading(op, fc, runId))
                    yield break;
                if (handsAnimator == null)
                    continue;

                // While blending into the new state, track the state being blended to.
                var state = handsAnimator.IsInTransition(HandsLayer)
                    ? handsAnimator.GetNextAnimatorStateInfo(HandsLayer)
                    : handsAnimator.GetCurrentAnimatorStateInfo(HandsLayer);

                var progress = state.normalizedTime;
                var now = Time.time;

                if (state.loop || progress >= 1f)
                {
                    // Looping pose (idle/hidden) or clip done. Once our clip has played out, move on.
                    if (clipSeen && phase.StopWhenClipEnds)
                        break;
                    multiplier = 1f;
                    handsAnimator.speed = originalSpeed;
                }
                else if (state.fullPathHash == lastStateHash && progress > lastProgress && now > lastTime)
                {
                    clipSeen = true;
                    var actualRate = (progress - lastProgress) / (now - lastTime);

                    // At speed multiplier m the clip advances m / naturalLength per second.
                    var sample = multiplier / actualRate;
                    phase.NaturalLength = phase.NaturalLength > 0f
                        ? Mathf.Lerp(phase.NaturalLength, sample, 0.2f)
                        : sample;

                    var neededRate = (1f - progress) / Mathf.Max(phase.Deadline() - now, 0.05f);
                    // Smoothed correction; clamped so a noisy frame can't produce absurd speeds.
                    var target = Mathf.Clamp(multiplier * neededRate / actualRate, 0.25f, 4f);
                    multiplier = Mathf.Lerp(multiplier, target, 0.5f);
                    handsAnimator.speed = originalSpeed * multiplier;
                }

                lastStateHash = state.fullPathHash;
                lastProgress = progress;
                lastTime = now;
            }

            if (handsAnimator != null)
                handsAnimator.speed = originalSpeed;
        }

        /// <summary>The visual "round appears in weapon" step that the reload animation would normally trigger.</summary>
        private static void PutRoundInWeapon(SingleBarrelReloadOperation op)
        {
            try
            {
                if (op._reloadSingleBarrelResult != null)
                    op.OnMagAppeared();
            }
            catch (Exception e)
            {
                Log.LogWarning($"Could not place rocket model in launcher: {e.Message}");
            }
        }

        private static void FinishReload(SingleBarrelReloadOperation op, FirearmController fc)
        {
            try
            {
                // Clear the reload trigger that the launcher's animator never consumed.
                op.FirearmsAnimator?.ResetReload();

                // Runs OnRemoveShellEvent -> OnShellEjectEvent -> OnAddAmmoInChamber:
                // commits the inventory change, fires the reload callback and returns to idle.
                op.FastForward();

                // The animator's idle-start event normally follows a reload; it resets the body
                // reload pose and the controller's internal "busy" flags. Raise it ourselves.
                As<IdleOperation>(fc.CurrentOperation)?.OnIdleStartEvent();
            }
            catch (Exception e)
            {
                Log.LogError($"Failed to finish rocket launcher reload: {e}");
            }
        }
    }
}
