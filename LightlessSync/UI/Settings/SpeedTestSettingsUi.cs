using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.Settings;

internal sealed class SpeedTestSettingsUi(SettingsContext context, RuntimeScopeWorkTracker workTracker)
{
    private FileTransferConnection? _connection;
    private Task<IReadOnlyList<string>>? _task;
    private CancellationTokenSource? _cancellation;

    internal IReadOnlyList<string>? DrawControls(FileTransferCatalogSnapshot catalog)
    {
        if (_connection is not null && !ReferenceEquals(_connection, catalog.Connection))
            Reset();

        if (catalog.Servers is not { Servers.Count: > 0 } servers)
            return null;

        if (_task is not { IsCompleted: false })
        {
            if (context.UiShared.IconTextButton(FontAwesomeIcon.ArrowRight, "Start Speed Test"))
                Start(servers);
        }
        else
        {
            ImGui.TextUnformatted("Running speed test to file servers...");
            if (context.UiShared.IconTextButton(FontAwesomeIcon.Ban, "Cancel Speed Test"))
                _cancellation?.Cancel();
        }

        if (_task is { IsCompletedSuccessfully: true })
            return _task.Result;
        if (_task is { IsCanceled: true })
            ImGui.TextUnformatted("Speed test canceled.");
        else if (_task is { IsFaulted: true })
            ImGui.TextColored(ImGuiColors.DalamudRed, "Speed test failed. See /xllog for details.");
        return null;
    }

    internal void Start(FileTransferServerList servers)
    {
        Reset();
        _connection = servers.Connection;
        _cancellation = new();
        workTracker.TryRun(token => SettingsHelper.RunSpeedTestAsync(context.FileTransferOrchestrator, servers, token),
            _cancellation.Token, out _task);
        _ = ObserveFailureAsync(_task);
    }

    private async Task ObserveFailureAsync(Task task)
    {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (task.IsFaulted)
            context.Logger.LogWarning(task.Exception, "Could not complete the file server speed test");
    }

    internal void Reset()
    {
        CancellationTokenSource? cancellation = _cancellation;
        Task? task = _task;
        _connection = null;
        _task = null;
        _cancellation = null;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            _ = DisposeAfterCompletionAsync(cancellation, task ?? Task.CompletedTask);
        }
    }

    private static async Task DisposeAfterCompletionAsync(CancellationTokenSource cancellation, Task task)
    {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancellation.Dispose();
    }
}
