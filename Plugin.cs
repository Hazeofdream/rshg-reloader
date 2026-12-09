using System;
using System.Collections;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using UnityEngine;
using FirearmController = EFT.Player.FirearmController;
using IdleOperation = EFT.Player.FirearmController.Idling;
using SingleBarrelReloadOperation = EFT.Player.FirearmController.ReloadSingleBarrelOperation;

// Built against SPT 4.1.x's remapped Assembly-CSharp. SPT renames game types between releases
// (4.0.x had e.g. GClass2037 / SingleBarrelReloadOperationClass), so always compile against the
// install you actually play: a mismatch shows up as TypeLoadException when the plugin loads.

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
    /// </summary>
    [BepInPlugin("haze.rshgreloader", "RShG Reloader", "1.1.0")]
    public class Plugin : BaseUnityPlugin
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
        private const float ReloadTime = 2.5f;
        /// <summary>Point within the reload where the launcher starts coming back up.</summary>
        private const float SwapTime = 1.2f;
        /// <summary>Seconds after a reload finishes before the launcher can be fired.</summary>
        private const float PostReloadFireDelay = 0.2f;

        internal static ManualLogSource Log;
        internal static ConfigEntry<EReloadAnimation> Animation;

        private void Awake()
        {
            Log = Logger;

            Animation = Config.Bind("Reload", "Animation", EReloadAnimation.Holster,
                "Stand-in animation for rocket launcher reloads. If the launcher ever stays invisible after a reload, switch to Lower.");

            new Harmony("haze.rshgreloader").PatchAll(typeof(Plugin).Assembly);
            Log.LogInfo("RShG Reloader loaded");
        }

        /// <summary>Distinguishes reload runs, because operation objects are pooled and reused.</summary>
        private static readonly ConditionalWeakTable<SingleBarrelReloadOperation, StrongBox<int>> RunIds =
            new ConditionalWeakTable<SingleBarrelReloadOperation, StrongBox<int>>();

        [HarmonyPatch(typeof(SingleBarrelReloadOperation), nameof(SingleBarrelReloadOperation.Start))]
        private static class SingleBarrelReloadStartPatch
        {
            [HarmonyPostfix]
            private static void Postfix(SingleBarrelReloadOperation __instance)
            {
                try
                {
                    if (!(__instance.Weapon is RocketLauncher))
                        return;

                    var fc = __instance.Controller;
                    if (fc == null)
                        return;

                    var runId = ++RunIds.GetOrCreateValue(__instance).Value;
                    fc.StartCoroutine(ReloadRoutine(__instance, fc, runId));
                }
                catch (Exception e)
                {
                    Log.LogError($"Failed to start rocket launcher reload: {e}");
                }
            }
        }

        /// <summary>Time.time until which each controller's trigger is held back after a reload.</summary>
        private static readonly ConditionalWeakTable<FirearmController, StrongBox<float>> FireBlockedUntil =
            new ConditionalWeakTable<FirearmController, StrongBox<float>>();

        /// <summary>Ignores trigger presses on a rocket launcher until the post-reload delay has passed.</summary>
        [HarmonyPatch(typeof(IdleOperation), nameof(IdleOperation.SetTriggerPressed))]
        private static class PostReloadFireDelayPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(IdleOperation __instance, bool pressed)
            {
                if (!pressed || !(__instance.Weapon is RocketLauncher))
                    return true;

                var fc = __instance.Controller;
                return fc == null
                    || !FireBlockedUntil.TryGetValue(fc, out var until)
                    || Time.time >= until.Value;
            }
        }

        /// <summary>True while this exact reload run is still the controller's active operation.</summary>
        private static bool IsStillReloading(SingleBarrelReloadOperation op, FirearmController fc, int runId)
        {
            return fc != null
                && ReferenceEquals(fc.CurrentOperation, op)
                && RunIds.TryGetValue(op, out var box) && box.Value == runId;
        }

        private static IEnumerator ReloadRoutine(SingleBarrelReloadOperation op, FirearmController fc, int runId)
        {
            var animator = op.FirearmsAnimator;
            var mode = Animation.Value;

            var animate = animator != null && mode != EReloadAnimation.None;
            var handsAnimator = animate ? animator.Animator : null;
            var originalSpeed = handsAnimator?.speed ?? 1f;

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

                yield return FitAnimationToTime(handsAnimator, originalSpeed, SwapTime, op, fc, runId);
                if (!IsStillReloading(op, fc, runId))
                    yield break;

                PutRoundInWeapon(op);
                if (animate && mode == EReloadAnimation.Holster)
                    animator.SetActiveParam(true, true);
                else if (animate)
                    animator.SetInventory(fc.InventoryOpened);

                yield return FitAnimationToTime(handsAnimator, originalSpeed, ReloadTime - SwapTime, op, fc, runId);

                // If the game already finished/cancelled this reload (e.g. weapon swap), it handled cleanup.
                if (!IsStillReloading(op, fc, runId))
                    yield break;

                FireBlockedUntil.GetOrCreateValue(fc).Value = Time.time + PostReloadFireDelay;
                FinishReload(op, fc);
            }
            finally
            {
                // Never leave the hands animator sped up or slowed down, even if the reload was interrupted.
                if (handsAnimator != null)
                    handsAnimator.speed = originalSpeed;
            }
        }

        /// <summary>Hands animator layer that holds the weapon states (the game checks IDLE on this layer too).</summary>
        private const int HandsLayer = 1;

        /// <summary>
        /// Waits <paramref name="duration"/> seconds while scaling the hands animator's speed so the clip
        /// that just started (holster/draw, or lower/raise) finishes exactly at the end of that time.
        /// Clip lengths aren't known up front, so this measures how fast the clip is actually progressing
        /// each frame and corrects the speed toward the rate needed to end on time.
        /// </summary>
        private static IEnumerator FitAnimationToTime(IAnimator handsAnimator, float originalSpeed, float duration,
            SingleBarrelReloadOperation op, FirearmController fc, int runId)
        {
            var end = Time.time + duration;
            if (handsAnimator == null)
            {
                yield return new WaitForSeconds(duration);
                yield break;
            }

            var multiplier = 1f;
            var lastStateHash = 0;
            var lastProgress = -1f;
            var lastTime = 0f;

            while (Time.time < end)
            {
                yield return null;
                if (!IsStillReloading(op, fc, runId))
                    yield break;

                // While blending into the new state, track the state being blended to.
                var state = handsAnimator.IsInTransition(HandsLayer)
                    ? handsAnimator.GetNextAnimatorStateInfo(HandsLayer)
                    : handsAnimator.GetCurrentAnimatorStateInfo(HandsLayer);

                var progress = state.normalizedTime;
                var now = Time.time;

                if (state.loop || progress >= 1f)
                {
                    // Looping pose (e.g. hidden/idle) or clip already done: nothing to fit, play normally.
                    multiplier = 1f;
                    handsAnimator.speed = originalSpeed;
                }
                else if (state.fullPathHash == lastStateHash && progress > lastProgress && now > lastTime)
                {
                    var actualRate = (progress - lastProgress) / (now - lastTime);
                    var neededRate = (1f - progress) / Mathf.Max(end - now, 0.05f);
                    // Smoothed correction; clamped so a noisy frame can't produce absurd speeds.
                    var target = Mathf.Clamp(multiplier * neededRate / actualRate, 0.25f, 4f);
                    multiplier = Mathf.Lerp(multiplier, target, 0.5f);
                    handsAnimator.speed = originalSpeed * multiplier;
                }

                lastStateHash = state.fullPathHash;
                lastProgress = progress;
                lastTime = now;
            }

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
                if (fc.CurrentOperation is IdleOperation idle)
                    idle.OnIdleStartEvent();
            }
            catch (Exception e)
            {
                Log.LogError($"Failed to finish rocket launcher reload: {e}");
            }
        }
    }
}
