using System;
using System.Collections.Generic;
using System.Windows;
using XbotDeployer.Core;
using XbotDeployer.Core.Ai;

namespace XbotDeployer;

/// <summary>
/// 跨窗口 ShadowBot 目录写操作互斥闸门：允许迁移工具、环境共享、AI 配置与 AI 诊断完全独立同时打开与切换，
/// 仅在存在真实磁盘读写冲突的任务执行期间互斥，避免并发打包与硬链接/回滚互相破坏文件。
/// </summary>
internal sealed class WorkspaceMutationGate
{
    private readonly object _sync = new();
    private string? _activeOperation;
    private long _leaseId;

    public string? CurrentOperation
    {
        get
        {
            lock (_sync) return _activeOperation;
        }
    }

    public bool IsBusy => CurrentOperation is not null;

    public IDisposable? TryAcquire(string operationLabel, out string? activeOperation)
    {
        if (string.IsNullOrWhiteSpace(operationLabel))
        {
            throw new ArgumentException("操作描述不能为空。", nameof(operationLabel));
        }

        lock (_sync)
        {
            if (_activeOperation is not null)
            {
                activeOperation = _activeOperation;
                return null;
            }

            _activeOperation = operationLabel.Trim();
            var token = ++_leaseId;
            activeOperation = null;
            return new Lease(this, token);
        }
    }

    private void Release(long token)
    {
        lock (_sync)
        {
            if (_leaseId == token)
            {
                _activeOperation = null;
            }
        }
    }

    private sealed class Lease(WorkspaceMutationGate gate, long token) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Release(token);
            }
        }
    }
}

internal sealed record EnvShareChangeEventArgs(string Summary, bool AppsAffected, bool HookAffected);

/// <summary>
/// 独立多窗口协调中心：管理迁移工具、环境共享、AI 配置、常用联系人与 AI 诊断窗口的
/// 独立非模态激活（Owner=null，可自由切换与最小化）以及跨窗口实时状态同步事件。
/// </summary>
internal static class WindowCoordinator
{
    private static MainWindow? _mainWindow;
    private static EnvShareWindow? _envShareWindow;
    private static AiSettingsWindow? _aiSettingsWindow;
    private static ContactsWindow? _contactsWindow;

    public static WorkspaceMutationGate ShadowBotGate { get; } = new();

    public static event EventHandler? AiConfigChanged;
    public static event EventHandler? AiSkillsChanged;
    public static event EventHandler? ContactsChanged;
    public static event EventHandler<EnvShareChangeEventArgs>? EnvShareChanged;

    public static void RegisterMainWindow(MainWindow window)
    {
        _mainWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_mainWindow, window)) _mainWindow = null;
        };
    }

    public static MainWindow ShowOrActivateMain()
    {
        if (_mainWindow is { IsLoaded: true })
        {
            BringToFront(_mainWindow);
            return _mainWindow;
        }

        var win = new MainWindow();
        if (Application.Current is not null)
        {
            Application.Current.MainWindow = win;
        }
        win.Show();
        BringToFront(win);
        return win;
    }

    public static EnvShareWindow ShowOrActivateEnvShare()
    {
        if (_envShareWindow is { IsLoaded: true })
        {
            BringToFront(_envShareWindow);
            return _envShareWindow;
        }

        var win = new EnvShareWindow
        {
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        _envShareWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_envShareWindow, win)) _envShareWindow = null;
        };
        win.Show();
        BringToFront(win);
        return win;
    }

    public static AiSettingsWindow ShowOrActivateAiSettings(int? tabIndex = null, AiConfigStore? configStore = null)
    {
        if (_aiSettingsWindow is { IsLoaded: true })
        {
            if (tabIndex is int idx)
            {
                _aiSettingsWindow.SelectTab(idx);
            }
            BringToFront(_aiSettingsWindow);
            return _aiSettingsWindow;
        }

        var win = new AiSettingsWindow(configStore, tabIndex ?? 0)
        {
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        _aiSettingsWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_aiSettingsWindow, win)) _aiSettingsWindow = null;
        };
        win.Show();
        BringToFront(win);
        return win;
    }

    public static ContactsWindow ShowOrActivateContacts(ContactsDb? db = null)
    {
        if (_contactsWindow is { IsLoaded: true })
        {
            BringToFront(_contactsWindow);
            return _contactsWindow;
        }

        var win = new ContactsWindow(db ?? new ContactsDb())
        {
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        _contactsWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_contactsWindow, win)) _contactsWindow = null;
        };
        win.Show();
        BringToFront(win);
        return win;
    }

    public static AiDiagnoseWindow OpenAiDiagnose(
        string scope,
        string? targetError,
        string recentLogs,
        string? safeMetadata = null,
        string? shadowBotRoot = null,
        IReadOnlyList<string>? explicitSecrets = null,
        AiConfigStore? configStore = null,
        bool autoStart = true)
    {
        var win = new AiDiagnoseWindow(
            scope: scope,
            targetError: targetError,
            recentLogs: recentLogs,
            safeMetadata: safeMetadata,
            shadowBotRoot: shadowBotRoot,
            explicitSecrets: explicitSecrets,
            configStore: configStore,
            autoStart: autoStart)
        {
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        win.Show();
        BringToFront(win);
        return win;
    }

    public static void NotifyAiConfigChanged() => AiConfigChanged?.Invoke(null, EventArgs.Empty);
    public static void NotifyAiSkillsChanged() => AiSkillsChanged?.Invoke(null, EventArgs.Empty);
    public static void NotifyContactsChanged() => ContactsChanged?.Invoke(null, EventArgs.Empty);
    public static void NotifyEnvShareChanged(string summary, bool appsAffected = false, bool hookAffected = false)
        => EnvShareChanged?.Invoke(null, new EnvShareChangeEventArgs(summary, appsAffected, hookAffected));

    private static void BringToFront(Window win)
    {
        if (win.WindowState == WindowState.Minimized)
        {
            win.WindowState = WindowState.Normal;
        }
        win.Activate();
    }
}