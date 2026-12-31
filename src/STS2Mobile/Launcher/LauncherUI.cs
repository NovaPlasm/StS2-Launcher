using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Launcher.Components;
using STS2Mobile.Patches;

namespace STS2Mobile.Launcher;

// Thin wrapper Control that initializes the MVC launcher components and
// processes a main-thread action queue so SteamKit callbacks can update the UI.
public class LauncherUI : Control
{
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private LauncherModel _model;
    private LauncherView _view;
    private LauncherController _controller;
    private bool _inGameMode;
    private float _builtScale;
    private Vector2 _viewportSize;

    public void Initialize()
    {
        ZIndex = 100;

        try
        {
            var vpSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
            _viewportSize = vpSize;
            _builtScale = ViewportFit.ScaleFor(vpSize);
            ViewportFit.Apply(this, _builtScale, vpSize);

            _model = new LauncherModel(OS.GetDataDir());
            _model.InGameMode = _inGameMode;
            _view = new LauncherView(this, _builtScale);
            _controller = new LauncherController(_model, _view, a => _mainThreadQueue.Enqueue(a));

            PatchHelper.Log($"LauncherUI initialized. Viewport={vpSize}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"BuildUI FAILED: {ex}");
            return;
        }

        LauncherPatches.CloudSyncEnabled = LauncherModel.LoadCloudSyncPref();

        // Prevent Android back button from quitting while the launcher is active.
        GetTree().AutoAcceptQuit = false;

        GetTree().ProcessFrame += OnProcessFrame;
        TreeExiting += OnExitTree;
        _controller.Start();
    }

    public void SetGameMode(bool inGameMode) => _inGameMode = inGameMode;

    public Task WaitForLaunch() => _model.WaitForLaunch();

    private void OnProcessFrame()
    {
        while (_mainThreadQueue.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"UI update error: {ex.Message}");
            }
        }

        RefitIfResized();
        _view?.UpdateKeyboardOffset();
    }

    private void RefitIfResized()
    {
        var vpSize = GetViewport()?.GetVisibleRect().Size ?? _viewportSize;
        if (vpSize == _viewportSize || vpSize.X <= 0 || vpSize.Y <= 0)
            return;

        _viewportSize = vpSize;
        ViewportFit.Apply(this, _builtScale, vpSize);
        _view?.OnResized();
        PatchHelper.Log($"Launcher refitted to viewport {vpSize}");
    }

    private void OnExitTree()
    {
        GetTree().ProcessFrame -= OnProcessFrame;
        GetTree().AutoAcceptQuit = true;
        _model?.Dispose();
    }
}
