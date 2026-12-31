using System;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Patches;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher;

// Wires model events to view updates and handles the launcher UI state machine.
// All model callbacks are marshalled to the main thread before updating the view.
public class LauncherController
{
    private readonly LauncherModel _model;
    private readonly LauncherView _view;
    private readonly Action<Action> _runOnMainThread;
    private volatile bool _checkingForUpdates;
    private volatile bool _downloading;

    public LauncherController(
        LauncherModel model,
        LauncherView view,
        Action<Action> runOnMainThread
    )
    {
        _model = model;
        _view = view;
        _runOnMainThread = runOnMainThread;
    }

    public void Start()
    {
        _model.SessionStateChanged += s => _runOnMainThread(() => UpdateUI(s));
        _model.LogReceived += msg => _runOnMainThread(() => _view.AppendLog(msg));
        PatchHelper.LogEmitted += msg =>
        {
            if (msg.StartsWith("[Cloud]"))
                _runOnMainThread(() => _view.AppendLog(msg));
        };
        _model.CodeNeeded += wasIncorrect =>
            _runOnMainThread(() =>
            {
                _view.Login.Visible = false;
                _view.Code.Show(wasIncorrect);
            });
        _model.DownloadProgressChanged += p =>
            _runOnMainThread(() =>
            {
                _view.Download.SetProgress(
                    p.Percentage,
                    $"{LauncherModel.FormatSize(p.DownloadedBytes)} / {LauncherModel.FormatSize(p.TotalBytes)} ({p.Percentage:F1}%)"
                );
                _view.AppendLog(p.CurrentFile);
            });
        _model.DownloadLogReceived += msg => _runOnMainThread(() => _view.AppendLog(msg));
        _model.DownloadCompleted += () =>
            _runOnMainThread(() =>
            {
                EndDownload();
                _view.SetStatus("Download complete! Restart to play.");
                _view.Download.Visible = false;
                if (LauncherModel.GameFilesReady())
                    _view.Actions.ShowLaunch(LaunchText, showCloudSync: false, showUpdate: false);
                else
                    _view.Actions.ShowRetry();
            });
        _model.DownloadFailed += msg =>
            _runOnMainThread(() =>
            {
                EndDownload();
                if (msg == null)
                {
                    _view.Download.Reset();
                    return;
                }
                _view.SetStatus($"Download failed: {msg}");
                _view.Download.Reset("RETRY DOWNLOAD");
            });
        _model.DownloadCancelled += () =>
            _runOnMainThread(() =>
            {
                EndDownload();
                _view.SetStatus("Download cancelled");
                _view.Download.SetButtonDisabled(false);
            });
        _model.UpdateCheckCompleted += hasUpdate =>
            _runOnMainThread(() =>
            {
                if (hasUpdate)
                {
                    _view.Actions.HideAll();
                    _view.Download.Visible = true;
                    _view.Download.Reset("UPDATE GAME FILES");
                    _view.SetStatus("Update available!");
                }
                else
                {
                    _view.Actions.SetUpdateButtonText("UP TO DATE");
                }
            });
        _model.UpdateCheckFailed += msg =>
            _runOnMainThread(() =>
            {
                _view.Actions.SetUpdateButtonText("CHECK FAILED");
                _view.Actions.SetUpdateButtonDisabled(false);
                _view.AppendLog($"Update check failed: {msg}");
            });

        _view.Login.LoginRequested += OnLoginPressed;
        _view.Code.CodeSubmitted += OnCodeSubmitPressed;
        _view.Branch.SwitchRequested += OnBranchSwitchPressed;
        _view.Download.DownloadRequested += OnDownloadPressed;
        _view.Actions.LaunchPressed += OnLaunchPressed;
        _view.Actions.RetryPressed += OnRetryPressed;
        _view.Actions.LocalBackupToggled += OnLocalBackupToggled;
        _view.Actions.CloudSyncToggled += OnCloudSyncToggled;
        _view.Actions.CloudPushPressed += OnCloudPushPressed;
        _view.Actions.CloudPullPressed += OnCloudPullPressed;
        _view.Actions.CheckForUpdatesPressed += OnCheckForUpdatesPressed;

        var localBackupPref = LauncherModel.LoadLocalBackupPref();
        _view.Actions.SetLocalBackupChecked(localBackupPref);
        CloudSyncCoordinator.LocalBackupEnabled = localBackupPref;
        if (localBackupPref)
            AppPaths.EnsureExternalDirectories();
        _view.Actions.SetCloudSyncChecked(LauncherModel.LoadCloudSyncPref());

        // Outside game mode with a complete install, the game's patches failed to apply.
        if (!_model.InGameMode && !_model.NeedsDownload)
            _view.AppendColoredLog(
                "This launcher version could not patch the installed game build "
                    + $"({GameBranch.DisplayName(_model.SelectedBranch)} branch). "
                    + "Switch game branch or update the launcher.",
                YellowLog
            );

        var result = _model.StartSession();
        HandleFastPath(result);
    }

    private string LaunchText => _model.CanPlayInPlace ? "PLAY" : "RESTART APP";

    // Shows either the launch controls or the download prompt, depending on whether
    // the files on disk match the selected branch.
    private void ShowGameState(bool showUpdate = true)
    {
        _view.Branch.ShowBranch(_model.SelectedBranch);

        if (_model.NeedsDownload)
        {
            _view.Actions.HideAll();
            _view.Download.Visible = true;
            _view.Download.Reset(DownloadText());
        }
        else
        {
            _view.Download.Visible = false;
            _view.Actions.ShowLaunch(LaunchText, showCloudSync: true, showUpdate);
        }
    }

    private string DownloadText()
    {
        if (_model.DownloadInterrupted)
            return "RESUME DOWNLOAD";
        if (!LauncherModel.GameFilesReady())
            return "DOWNLOAD GAME FILES";
        return $"DOWNLOAD {GameBranch.DisplayName(_model.SelectedBranch).ToUpperInvariant()} BUILD";
    }

    private void EndDownload()
    {
        _downloading = false;
        _view.Branch.SetDisabled(false);
    }

    private void HandleFastPath(FastPathResult result)
    {
        switch (result)
        {
            case FastPathResult.ReadyToLaunch:
                _view.SetStatus($"Welcome back, {_model.AccountName}");
                ShowGameState();
                break;

            case FastPathResult.AutoConnect:
                _model.Connect();
                StartConnectionTimeout();
                break;

            case FastPathResult.ShowLogin:
                _view.SetStatus("Enter your Steam credentials");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;
        }
    }

    private async void StartConnectionTimeout()
    {
        await Task.Delay(10000);

        if (_model.ConnectionResolved)
            return;

        var state = _model.SessionState;
        if (
            state
            is SessionState.Connecting
                or SessionState.Authenticating
                or SessionState.VerifyingOwnership
        )
        {
            if (_model.HasOwnershipMarker() && !_model.NeedsDownload)
            {
                _runOnMainThread(() =>
                {
                    _view.SetStatus("No connection — saved credentials will be used");
                    _view.AppendLog("Connection timed out. Valid ownership marker found.");
                    ShowGameState(showUpdate: false);
                });
            }
            else
            {
                _runOnMainThread(() =>
                {
                    _view.SetStatus("Connection failed. Internet required for first launch.");
                    _view.Actions.ShowRetry();
                });
            }
        }
    }

    // Updates visible sections and status text based on session state transitions.
    private void UpdateUI(SessionState state)
    {
        if (
            _model.AwaitingCode
            && state
                is SessionState.Connecting
                    or SessionState.WaitingForCredentials
                    or SessionState.Authenticating
        )
            return;

        if (_checkingForUpdates)
            return;

        // Keep the progress bar up while a download connects. Failures still fall
        // through so an expired login shows the login form.
        if (_downloading && state != SessionState.Failed)
            return;

        // After successful login, ignore session disconnects — cloud ops use
        // their own token-based connections, so the launcher session dropping is expected.
        if (state == SessionState.Disconnected && _model.ConnectionResolved)
            return;

        _view.HideAllSections();

        switch (state)
        {
            case SessionState.Connecting:
                _view.SetStatus("Connecting to Steam...");
                break;

            case SessionState.WaitingForCredentials:
                _view.SetStatus("Enter your Steam credentials");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;

            case SessionState.Authenticating:
                _view.SetStatus("Authenticating...");
                break;

            case SessionState.VerifyingOwnership:
                _view.SetStatus("Verifying game ownership...");
                break;

            case SessionState.LoggedIn:
                _model.ConnectionResolved = true;
                _view.SetStatus($"Logged in as {_model.AccountName}");
                ShowGameState();
                break;

            case SessionState.Failed:
                _model.ConnectionResolved = true;
                _view.SetStatus($"Error: {_model.FailReason}");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;

            case SessionState.Disconnected:
                _view.SetStatus("Enter your Steam credentials");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;
        }
    }

    private async void OnLoginPressed(string username, string password)
    {
        _view.Login.SetDisabled(true);
        _view.Login.ClearPassword();
        await _model.LoginAsync(username, password);
    }

    private void OnCodeSubmitPressed(string code)
    {
        _view.SetStatus("Verifying code...");
        _model.SubmitCode(code);
    }

    private void OnBranchSwitchPressed()
    {
        var target = _model.SelectedBranch == GameBranch.Beta ? GameBranch.Public : GameBranch.Beta;

        var warning =
            target == GameBranch.Beta
                ? "Switch to the beta branch?\nBeta builds may not work with this launcher. "
                    + "Saves are shared between branches, and saves used on beta may not load "
                    + "on public, so back them up first."
                : "Switch to the public branch?\nSaves already used on beta may not load "
                    + "on public, so back them up first.";

        ShowConfirmation(
            warning,
            () =>
            {
                _model.SelectedBranch = target;
                _view.SetStatus($"{GameBranch.DisplayName(target)} branch selected");
                ShowGameState();
            }
        );
    }

    private async void OnDownloadPressed()
    {
        _downloading = true;
        _view.Branch.SetDisabled(true);
        _view.Download.ShowProgress("Connecting to Steam...");
        await _model.StartDownloadAsync();
    }

    private async void OnCheckForUpdatesPressed()
    {
        _checkingForUpdates = true;
        _view.Branch.SetDisabled(true);
        _view.Actions.SetUpdateButtonDisabled(true);
        _view.Actions.SetUpdateButtonText("Checking...");

        // Check for launcher (APK) updates from GitHub in parallel with game file updates.
        var appUpdateTask = CheckAppUpdateAsync();
        await _model.CheckForUpdatesAsync();
        await appUpdateTask;

        _checkingForUpdates = false;
        _runOnMainThread(() => _view.Branch.SetDisabled(false));
    }

    private static readonly Color YellowLog = new(1f, 0.85f, 0.2f);

    private async Task CheckAppUpdateAsync()
    {
        try
        {
            var result = await AppUpdateChecker.CheckAsync();
            if (!result.HasUpdate)
            {
                _runOnMainThread(() => _view.AppendLog("Launcher is up to date"));
            }
            else
            {
                _runOnMainThread(() =>
                {
                    _view.AppendColoredLog(
                        $"Launcher update available: v{result.LatestVersion} — "
                            + "download at https://github.com/Ekyso/StS2-Launcher/releases/latest",
                        YellowLog
                    );
                    _view.SetStatus(
                        $"Launcher update available! Visit GitHub to download v{result.LatestVersion}"
                    );
                });
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] App update check failed: {ex.Message}");
        }
    }

    private void OnLocalBackupToggled(bool pressed)
    {
        if (pressed && !AppPaths.HasStoragePermission())
            AppPaths.RequestStoragePermission();

        if (pressed)
            AppPaths.EnsureExternalDirectories();

        LauncherModel.SaveLocalBackupPref(pressed);
        CloudSyncCoordinator.LocalBackupEnabled = pressed;
    }

    private void OnCloudSyncToggled(bool pressed)
    {
        LauncherModel.SaveCloudSyncPref(pressed);
        LauncherPatches.CloudSyncEnabled = pressed;
    }

    private void OnCloudPushPressed()
    {
        ShowConfirmation(
            "Push local saves to cloud?\nThis will overwrite your cloud saves.",
            () =>
            {
                _view.Actions.SetPushPullDisabled(true);
                _view.AppendLog("Pushing local saves to cloud...");
                Task.Run(async () =>
                {
                    await CloudSyncCoordinator.ManualPushAllAsync(
                        LauncherPatches.SavedAccountName,
                        LauncherPatches.SavedRefreshToken
                    );
                    _runOnMainThread(() =>
                    {
                        _view.AppendLog("Push complete.");
                        _view.Actions.SetPushPullDisabled(false);
                    });
                });
            }
        );
    }

    private void OnCloudPullPressed()
    {
        ShowConfirmation(
            "Pull cloud saves to local?\nThis will overwrite your local saves.",
            () =>
            {
                _view.Actions.SetPushPullDisabled(true);
                _view.AppendLog("Pulling cloud saves to local...");
                Task.Run(async () =>
                {
                    await CloudSyncCoordinator.ManualPullAllAsync(
                        LauncherPatches.SavedAccountName,
                        LauncherPatches.SavedRefreshToken
                    );
                    _runOnMainThread(() =>
                    {
                        _view.AppendLog("Pull complete.");
                        _view.Actions.SetPushPullDisabled(false);
                    });
                });
            }
        );
    }

    private void ShowConfirmation(string message, Action onConfirmed)
    {
        _view.ShowConfirmation(message, onConfirmed);
    }

    private void OnRetryPressed()
    {
        var result = _model.Retry();
        HandleFastPath(result);
    }

    private void OnLaunchPressed() => _model.Launch();
}
