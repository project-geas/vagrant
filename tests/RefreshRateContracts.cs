// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Wol.Engine;
using Wol.Engine.Display;

namespace Wol.Games.Vagrant.Tests;

/// <summary>
/// Headless validation of refresh-rate availability and continuous pose interpolation
/// across standard and arbitrary monitor refresh rates (60, 75, 90, 100, 120, 144, 165, 175, 240, 360 Hz).
/// </summary>
public partial class RefreshRateContracts : Node
{
    private static readonly double[] MonitorRefreshRates =
    {
        59.94, 60.0, 75.0, 90.0, 100.0, 119.88, 120.0, 138.0, 143.85, 144.0, 165.0, 170.0, 175.0, 239.76, 240.0, 280.0, 360.0, 480.0
    };

    private static readonly double[] RenderTestRates =
    {
        60.0, 75.0, 90.0, 100.0, 120.0, 144.0, 165.0, 175.0, 240.0, 360.0
    };

    public override void _Ready()
    {
        var failures = new List<string>();
        try
        {
            var display = GetNode<DisplaySettings>("/root/DisplaySettings");
            var sceneManager = GetNode<SceneManager>("/root/SceneManager");

            ValidateAvailableFrameRates(display, failures);
            ValidateContinuousInterpolation(sceneManager, sourceHz: 30.0, failures);
            ValidateContinuousInterpolation(sceneManager, sourceHz: 60.0, failures);
            ValidateSnapAndToggle(sceneManager, failures);

            if (failures.Count == 0)
            {
                GD.Print("VAGRANT_REFRESH_RATE_CONTRACTS_PASS");
                GetTree().Quit(0);
            }
            else
            {
                foreach (var failure in failures)
                    GD.PushError("REFRESH_RATE_FAIL: " + failure);
                GD.Print($"VAGRANT_REFRESH_RATE_CONTRACTS_FAIL count={failures.Count}");
                GetTree().Quit(1);
            }
        }
        catch (Exception ex)
        {
            GD.PushError("VAGRANT_REFRESH_RATE_CONTRACTS_EXCEPTION: " + ex);
            GetTree().Quit(1);
        }
    }

    private static void ValidateAvailableFrameRates(DisplaySettings display, List<string> failures)
    {
        foreach (double refresh in MonitorRefreshRates)
        {
            var rates = display.AvailableFrameRates(refresh);
            int rounded = (int)Math.Round(refresh);
            GD.Print($"AVAILABLE_RATES monitor={refresh:F2}Hz -> [{string.Join(", ", rates)}]");
            if (!rates.Contains(rounded))
                failures.Add($"Monitor {refresh:F2}Hz: AvailableFrameRates({refresh:F2}) omitted native rate {rounded}Hz (got [{string.Join(", ", rates)}]).");
            if (refresh >= 119.5 && !rates.Contains(120))
                failures.Add($"Monitor {refresh:F2}Hz: AvailableFrameRates omitted 120Hz.");
            if (refresh >= 239.5 && !rates.Contains(240))
                failures.Add($"Monitor {refresh:F2}Hz: AvailableFrameRates omitted 240Hz.");
        }
    }

    private void ValidateContinuousInterpolation(SceneManager sceneManager, double sourceHz, List<string> failures)
    {
        sceneManager.RestorePresentationPoses();
        sceneManager.PresentationInterpolation = true;

        var probe = new Node3D { Name = $"InterpolationProbe_{(int)sourceHz}Hz" };
        AddChild(probe);

        double sourceDt = 1.0 / sourceHz;
        const double speed = 10.0; // 10 units / sec

        foreach (double renderHz in RenderTestRates)
        {
            sceneManager.RestorePresentationPoses();
            double renderDt = 1.0 / renderHz;
            double simTime = 0.0;
            double sourceAccum = 0.0;
            ulong frame = 1;

            // Initial pose at t=0 (snap)
            probe.Position = Vector3.Zero;
            sceneManager.CapturePresentationPose(probe, sourceDt, frame++, "test", snap: true, applyVisual: false);

            var sampledX = new List<(double t, float x)>();
            int renderFrames = (int)Math.Round(renderHz * 0.5); // 0.5s simulated
            for (int r = 0; r < renderFrames; r++)
            {
                simTime += renderDt;
                sourceAccum += renderDt;
                while (sourceAccum >= sourceDt - 1e-9)
                {
                    sourceAccum -= sourceDt;
                    double tickTime = simTime - sourceAccum;
                    probe.Position = new Vector3((float)(tickTime * speed), 0f, 0f);
                    sceneManager.CapturePresentationPose(probe, sourceDt, frame++, "test", snap: false, applyVisual: false);
                }

                sceneManager.AdvanceRenderFrame(renderDt);
                var sample = sceneManager.SamplePresentationPose(probe);
                sampledX.Add((simTime, sample.Item1.Origin.X));
            }

            // Skip the first 2 source ticks while the 2-pose interpolation window warms up.
            int warmup = (int)Math.Ceiling(2.0 * renderHz / sourceHz) + 1;
            var steady = sampledX.Skip(warmup).ToList();
            int distinctCount = 0;
            int backwardSteps = 0;
            float maxStep = 0f;
            for (int i = 1; i < steady.Count; i++)
            {
                float dx = steady[i].x - steady[i - 1].x;
                if (dx < -1e-4f) backwardSteps++;
                if (MathF.Abs(dx) > 1e-4f) distinctCount++;
                if (dx > maxStep) maxStep = dx;
            }

            int totalTransitions = Math.Max(1, steady.Count - 1);
            double uniqueRatio = (double)distinctCount / totalTransitions;
            GD.Print($"INTERP source={sourceHz:F0}Hz render={renderHz:F0}Hz transitions={totalTransitions} distinct={distinctCount} ({uniqueRatio:P1}) backward={backwardSteps} maxStep={maxStep:F4}");

            if (backwardSteps > 0)
                failures.Add($"source={sourceHz:F0}Hz render={renderHz:F0}Hz: {backwardSteps} backward pose jumps.");
            // At higher render rates than sourceHz, continuous interpolation should produce distinct poses on >80% of frames
            // (frame doubling/quadrupling would yield <= 50% at 60/120Hz or <= 25% at 240Hz).
            if (renderHz > sourceHz && uniqueRatio < 0.80)
                failures.Add($"source={sourceHz:F0}Hz render={renderHz:F0}Hz: only {uniqueRatio:P1} distinct frames (frames are being duplicated instead of continuously interpolated).");
        }

        sceneManager.RestorePresentationPoses();
        probe.QueueFree();
    }

    private void ValidateSnapAndToggle(SceneManager sceneManager, List<string> failures)
    {
        var probe = new Node3D { Name = "SnapProbe" };
        AddChild(probe);

        // 1. Snap must jump immediately without blending
        sceneManager.RestorePresentationPoses();
        sceneManager.PresentationInterpolation = true;
        probe.Position = new Vector3(0f, 0f, 0f);
        sceneManager.CapturePresentationPose(probe, 1.0 / 30.0, 1, "test", snap: true, applyVisual: false);
        probe.Position = new Vector3(100f, 0f, 0f);
        sceneManager.CapturePresentationPose(probe, 1.0 / 30.0, 2, "test", snap: true, applyVisual: false);
        sceneManager.AdvanceRenderFrame(1.0 / 240.0);
        var snapped = sceneManager.SamplePresentationPose(probe);
        if (MathF.Abs(snapped.Item1.Origin.X - 100f) > 1e-3f)
            failures.Add($"Snap cut blended instead of snapping: expected X=100, got X={snapped.Item1.Origin.X:F3}.");

        // 2. PresentationInterpolation=false must hold discrete pose
        sceneManager.RestorePresentationPoses();
        sceneManager.PresentationInterpolation = false;
        probe.Position = new Vector3(0f, 0f, 0f);
        sceneManager.CapturePresentationPose(probe, 1.0 / 30.0, 1, "test", snap: true, applyVisual: false);
        probe.Position = new Vector3(10f, 0f, 0f);
        sceneManager.CapturePresentationPose(probe, 1.0 / 30.0, 2, "test", snap: false, applyVisual: false);
        sceneManager.AdvanceRenderFrame(1.0 / 240.0);
        var discrete = sceneManager.SamplePresentationPose(probe);
        if (MathF.Abs(discrete.Item1.Origin.X - 10f) > 1e-3f && MathF.Abs(discrete.Item1.Origin.X - 0f) > 1e-3f)
            failures.Add($"PresentationInterpolation=false produced intermediate pose X={discrete.Item1.Origin.X:F3}.");

        sceneManager.RestorePresentationPoses();
        probe.QueueFree();
    }
}
