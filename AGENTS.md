# Agent Instructions

This project uses **bd** (beads) for issue tracking. Run `bd prime` for full workflow context.

> **Architecture in one line:** Issues live in a local Dolt database
> (`.beads/dolt/`); cross-machine sync uses `bd dolt push/pull` (a
> git-compatible protocol), stored under `refs/dolt/data` on your git
> remote — separate from `refs/heads/*` where your code lives.
> `.beads/issues.jsonl` is a passive export, not the wire protocol.
>
> See [sync-concepts](https://github.com/gastownhall/beads/blob/main/docs/core-concepts/sync-concepts.md)
> for the one-screen overview and anti-patterns (don't treat JSONL as the
> source of truth; don't `bd import` during normal operation; don't
> reach for third-party Dolt hosting before trying the default).

## Quick Reference

```bash
bd ready              # Find available work
bd show <id>          # View issue details
bd update <id> --claim  # Claim work atomically
bd close <id>         # Complete work
bd dolt push          # Push beads data to remote
```

## Non-Interactive Shell Commands

**ALWAYS use non-interactive flags** with file operations to avoid hanging on confirmation prompts.

Shell commands like `cp`, `mv`, and `rm` may be aliased to include `-i` (interactive) mode on some systems, causing the agent to hang indefinitely waiting for y/n input.

**Use these forms instead:**
```bash
# Force overwrite without prompting
cp -f source dest           # NOT: cp source dest
mv -f source dest           # NOT: mv source dest
rm -f file                  # NOT: rm file

# For recursive operations
rm -rf directory            # NOT: rm -r directory
cp -rf source dest          # NOT: cp -r source dest
```

**Other commands that may prompt:**
- `scp` - use `-o BatchMode=yes` for non-interactive
- `ssh` - use `-o BatchMode=yes` to fail instead of prompting
- `apt-get` - use `-y` flag
- `brew` - use `HOMEBREW_NO_AUTO_UPDATE=1` env var

## Project Architecture & Design Patterns

Addor is a Windows system tray application (.NET 10, WPF + WinForms `NotifyIcon`) that polls Azure DevOps for `@mention`s, work item assignments, and PR reviewer/comment alerts using the user's Azure CLI (`az login`) session, with optional AI triage and Claude/Codex session launching.

### Solution Layout & Boundaries

- **`src/Addor.Core`** (`net10.0`): Platform-agnostic core library with **zero WPF/WinForms/WinRT dependencies**. Contains all domain models, API clients, pollers, notification orchestration, AI triage, Claude Code retargeting/launching, config/persistence, reliability, logging, themes, and ViewModels.
- **`src/Addor`** (`net10.0-windows10.0.17763.0`, `UseWPF=true`, `UseWindowsForms=true`): Thin Windows desktop shell implementing the UI/OS seams defined in `Addor.Core`, plus XAML views, tray icon/menu, and single-file publishing (`addor.exe`).
- **`tests/Addor.Core.Tests`** (`net10.0`, xUnit): Fast, headless unit tests for `Addor.Core`.
- **`tests/Addor.Tests`** (`net10.0-windows10.0.17763.0`, xUnit): Windows/WPF/WinForms integration, shell, tray, theme, and packaging tests.
- `InternalsVisibleTo` exposes `Addor.Core` internals to `Addor`, `Addor.Core.Tests`, and `Addor.Tests`, and `Addor` internals to `Addor.Tests`.
- Build & test: `dotnet test` (solution root `Addor.sln`).

### Entry Point & Composition Root

1. `src/Addor/Program.cs` (`[STAThread]`): Acquires `SingleInstanceGuard` mutex -> builds `IHost` via `AppHostBuilder.BuildHost(args)` -> constructs `HiddenTrayApplication` (WPF `Application` with no main window) -> attaches `UnhandledExceptionWiring` -> runs WPF message loop.
2. `src/Addor/Shell/AppHostBuilder.cs`: Configures `StructuredFileLoggerProvider`, calls `services.AddAddorCore(...)`, and registers Windows-specific adapters (`WpfUiThreadDispatcher`, `TrayController`, `AlertBannerManager`, `AlertSoundPlayer`, `NativeToastAdapter`, `MentionHistoryPopoverService`, `SettingsWindowService`, `ClaudeRetargetDialogService`, `WindowsRegistryRunKeyStore`, `WindowsSystemPowerAndNetworkEvents`, `WindowsSystemThemeProvider`, `WpfThemeApplicator`).
3. `src/Addor.Core/Shell/AddorCoreServiceCollectionExtensions.cs`: Central DI registration for all core services, `HttpClient` pipelines, and `IHostedService` background workers (`AuthRecoveryCoordinator`, `WorkItemMentionPoller`, `PullRequestPollingService`, `PowerAndNetworkRecoveryService`, `NotificationCoordinator`).
4. `src/Addor.Core/Shell/AppLifecycle.cs`: Thread-safe shutdown coordination (`IAppLifecycle`) shared between the tray shell and unhandled exception wiring.

### Subsystem Map

| Area | `Addor.Core` (Logic & Interfaces) | `Addor` (Windows / UI Adapters) |
| --- | --- | --- |
| **Auth** | `AzureCliTokenProvider`, `CachingAzdoTokenProvider`, `AzdoAuthDelegatingHandler`, `AuthRecoveryCoordinator`, `UserIdentityService`, `AzureTenantService`, `HiddenProcessRunner` | — |
| **WorkItems** | `WorkItemApiClient`, `WorkItemMentionExtractor`, `WorkItemMentionPoller`, `JsonSeenMentionStore`, `JsonWorkItemAssignmentStateStore`, `HtmlSnippetFormatter` | — |
| **PullRequests** | `AzureDevOpsPrClient`, `PullRequestMentionExtractor`, `PullRequestOwnedCommentExtractor`, `PullRequestChangeTracker`, `PullRequestPollingService` | — |
| **Notifications** | `NotificationCoordinator`, `NotificationService`, `NotificationDispatcher`, `JsonNotificationStateStore`, `MentionHistoryViewModel`, `AlertBannerViewModel`, `MentionNotificationViewModel`, `AlertBannerLayoutCalculator`, `MentionHistoryPositionCalculator` | `AlertBannerManager` + `AlertBannerWindow`, `MentionHistoryPopoverService` + `MentionHistoryWindow`, `FullMessageWindow`, `NativeToastAdapter`, `AlertSoundPlayer`, `MarkdownFlowDocumentBuilder` |
| **Triage** | `NotificationTriageService`, `OpenAiCompatibleTriageClassifier`, `AiChatCompletionTransport`, `CliTriageProcessTransport`, `TriageResponseParser` | — |
| **ClaudeCode** | `ClaudeSessionLauncher`, `OpenAiCompatibleClaudeRetargetSuggestionService`, `ClaudeRetargetDialogViewModel`, `ClaudeRetargetFallbackBuilder`, `ClaudeRetargetResponseParser`, `SystemTerminalProcessStarter` | `ClaudeRetargetDialogService` + `ClaudeRetargetDialogWindow` |
| **Reliability** | `ResilientHttpDelegatingHandler`, `RetryAfterParser`, `PollingBackoffState`, `PollingHealthCoordinator`, `PowerAndNetworkRecoveryService` | `WindowsSystemPowerAndNetworkEvents` |
| **Configuration & Settings** | `AppConfig`, `JsonConfigService`, `ConfigValidation`, `SettingsViewModel`, `RepositoryMappingEditorViewModel` | `SettingsWindowService` + `SettingsWindow` |
| **Themes** | `ThemeService`, `EffectiveTheme` | `WpfThemeApplicator`, `WindowsSystemThemeProvider`, `WindowTitleBarThemeHelper`, `DarkTheme.xaml`, `LightTheme.xaml` |
| **Tray** | `ITrayController`, `IUiThreadDispatcher`, `SynchronousUiThreadDispatcher`, `TrayTooltipFormatter` | `TrayController`, `ThemedTrayMenuRenderer`, `TrayIconFactory`, `WpfUiThreadDispatcher` |
| **Infrastructure & Logging** | `AppPaths`, `SingleInstanceGuard`, `StartupRegistrationService`, `StructuredFileLoggerProvider`, `LogSecretRedactor`, `LogDirectoryOpener` | `WindowsRegistryRunKeyStore` |

### Key Design Patterns

- **Ports & Adapters (Hexagonal Seam)**: Keep business logic, layout math, parsing, and ViewModels in `Addor.Core` behind interfaces; keep Win32/WPF/WinForms/UWP calls isolated in `Addor`. Never add WPF/WinForms references to `Addor.Core`.
- **Event-Driven Notification Pipeline**:
  - `WorkItemMentionPoller` and `PullRequestPollingService` (`IHostedService`, serialized per-poller via `SemaphoreSlim _pollGate`) emit typed domain events (`MentionsDetected`, `AssignmentAlertsDetected`, `ReviewerAlertsDetected`, `OwnedPrCommentAlertsDetected`).
  - `NotificationCoordinator` (`IHostedService`) subscribes to poller events -> records items in `NotificationService` -> optionally runs AI triage under a bounded `SemaphoreSlim` (`_triageConcurrencyLimiter`) -> handles `NotificationService.NotificationRaised` by calling `NotificationDispatcher`.
  - `NotificationDispatcher` routes alerts by `NotificationMode` (`Banner`, `NativeToast`, or `Silent`).
- **HTTP DelegatingHandler Chain (Decorator / Chain of Responsibility)**:
  - The Azure DevOps `HttpClient` chains `AzdoAuthDelegatingHandler` -> `ResilientHttpDelegatingHandler` -> `SocketsHttpHandler` (`PooledConnectionLifetime = 2m`, `AllowAutoRedirect = false`).
  - `CachingAzdoTokenProvider` wraps `AzureCliTokenProvider` with a `SemaphoreSlim` single-flight cache; `AzdoAuthDelegatingHandler` attaches the bearer token, forces refresh on 401, and updates `IAuthStateTracker`.
  - `ResilientHttpDelegatingHandler` handles transient HTTP retries and `Retry-After` parsing (`RetryAfterParser`).
  - AI Triage and Claude Retarget suggestion services use **separate** `HttpClient` instances (`Timeout = InfiniteTimeSpan`) so Azure DevOps auth headers are never leaked to external AI endpoints.
- **Recovery & Health Coordinators**:
  - `AuthRecoveryCoordinator` (`IHostedService`) listens to `IAuthStateTracker.AuthStateChanged` and tray `RunAzLoginRequested` to launch `az login` and recover auth state.
  - `PowerAndNetworkRecoveryService` (`IHostedService`) listens to `ISystemPowerAndNetworkEvents` (sleep/resume, network changes) to trigger recovery polls.
  - `PollingBackoffState` + `PollingHealthCoordinator` (`IPollingHealthReporter`) manage exponential backoff and surface health status to the tray.
- **Shared AI Transports & Deterministic Fallbacks**:
  - Both Triage (`OpenAiCompatibleTriageClassifier`) and Claude Retarget (`OpenAiCompatibleClaudeRetargetSuggestionService`) reuse `AiChatCompletionTransport` (HTTP: `Local`, `OpenAi`, `Anthropic`) and `CliTriageProcessTransport` (CLI: `ClaudeCli`, `CodexCli`, `CustomCli`).
  - Parsers are isolated (`TriageResponseParser`, `ClaudeRetargetResponseParser`), and retargeting falls back cleanly via `ClaudeRetargetFallbackBuilder` when AI is unavailable.
- **Atomic, Corrupt-Tolerant JSON Persistence**:
  - All local files live under `%LOCALAPPDATA%\addor\` via `AppPaths` (`config.json`, `seen-mentions.json`, `workitem-assignments.json`, `notifications.json`, `logs/`).
  - All four JSON stores (`JsonConfigService`, `JsonNotificationStateStore`, `JsonSeenMentionStore`, `JsonWorkItemAssignmentStateStore`) use thread-safe locking, atomic temp-file + `File.Move` writes, and corrupt-file backup/recovery. Follow this pattern for any new file store.
- **MVVM & UI Thread Marshaling**:
  - ViewModels live in `Addor.Core` and implement `INotifyPropertyChanged` directly without heavy MVVM frameworks.
  - Marshal cross-thread UI state changes through `IUiThreadDispatcher` (`WpfUiThreadDispatcher` at runtime, `SynchronousUiThreadDispatcher` in tests).
  - `ThemeService` reacts to `IConfigService.ConfigChanged` and `ISystemThemeProvider.SystemThemeChanged` and updates WPF resource dictionaries via `IWpfThemeApplicator`.
- **Structured Logging & Redaction**:
  - `StructuredFileLoggerProvider` writes rolling JSONL logs to `%LOCALAPPDATA%\addor\logs\` and scrubs tokens/secrets via `LogSecretRedactor`. Use `ILogger<T>` (with `NullLogger<T>.Instance` fallback when optional in constructors).

### Testing Conventions

- Uses **xUnit** with **no third-party mocking library** — write small, explicit hand-rolled fakes/stubs (e.g., fake `HttpMessageHandler`, `FakeTimeProvider` / `TimeProvider`, `SynchronousUiThreadDispatcher`).
- Place pure logic, parser, poller, HTTP, config, and store tests in `tests/Addor.Core.Tests`; place WPF/tray/shell/packaging tests in `tests/Addor.Tests`.
- Prefer deterministic tests using injected `TimeProvider`, temp directories for JSON stores, and offline HTTP stubs (see `ComprehensiveOfflineSuiteTests.cs`).

<!-- BEGIN BEADS INTEGRATION v:1 profile:minimal hash:1105d646 -->
## Beads Issue Tracker

This project uses **bd (beads)** for issue tracking. Run `bd prime` to see full workflow context and commands.

### Quick Reference

```bash
bd ready              # Find available work
bd show <id>          # View issue details
bd update <id> --claim  # Claim work
bd close <id>         # Complete work
```

### Rules

- Use `bd` for ALL task tracking — do NOT use TodoWrite, TaskCreate, or markdown TODO lists
- Run `bd prime` for detailed command reference and session close protocol
- Use `bd remember` for persistent knowledge — do NOT use MEMORY.md files

**Architecture in one line:** issues live in a local Dolt DB; sync uses `refs/dolt/data` on your git remote; `.beads/issues.jsonl` is a passive export. See https://github.com/gastownhall/beads/blob/main/docs/core-concepts/sync-concepts.md for details and anti-patterns.

## Agent Context Profiles

The managed Beads block is task-tracking guidance, not permission to override repository, user, or orchestrator instructions.

- **Conservative (default)**: Use `bd` for task tracking. Do not run git commits, git pushes, or Dolt remote sync unless explicitly asked. At handoff, report changed files, validation, and suggested next commands.
- **Minimal**: Keep tool instruction files as pointers to `bd prime`; use the same conservative git policy unless active instructions say otherwise.
- **Team-maintainer**: Only when the repository explicitly opts in, agents may close beads, run quality gates, commit, and push as part of session close. A current "do not commit" or "do not push" instruction still wins.

## Session Completion

This protocol applies when ending a Beads implementation workflow. It is subordinate to explicit user, repository, and orchestrator instructions.

1. **File issues for remaining work** - Create beads for anything that needs follow-up
2. **Run quality gates** (if code changed) - Tests, linters, builds
3. **Update issue status** - Close finished work, update in-progress items
4. **Handle git/sync by active profile**:
   ```bash
   # Conservative/minimal/default: report status and proposed commands; wait for approval.
   git status

   # Team-maintainer opt-in only, unless current instructions forbid it:
   git pull --rebase
   git push
   git status
   ```
5. **Hand off** - Summarize changes, validation, issue status, and any blocked sync/commit/push step

**Critical rules:**
- Explicit user or orchestrator instructions override this Beads block.
- Do not commit or push without clear authority from the active profile or the current user request.
- If a required sync or push is blocked, stop and report the exact command and error.
<!-- END BEADS INTEGRATION -->

<!-- BEGIN BEADS CODEX SETUP: generated by bd setup codex -->
## Beads Issue Tracker

Use Beads (`bd`) for durable task tracking in repositories that include it. Use the `beads` skill at `.agents/skills/beads/SKILL.md` (project install) or `~/.agents/skills/beads/SKILL.md` (global install) for Beads workflow guidance, then use the `bd` CLI for issue operations.

### Quick Reference

```bash
bd ready                # Find available work
bd show <id>            # View issue details
bd update <id> --claim  # Claim work
bd close <id>           # Complete work
bd prime                # Refresh Beads context
```

### Rules

- Use `bd` for all task tracking; do not create markdown TODO lists.
- Run `bd prime` when Beads context is missing or stale. Codex 0.129.0+ can load Beads context automatically through native hooks; use `/hooks` to inspect or toggle them.
- Keep persistent project memory in Beads via `bd remember`; do not create ad hoc memory files.

**Architecture in one line:** issues live in a local Dolt DB; sync uses `refs/dolt/data` on your git remote; `.beads/issues.jsonl` is a passive export. See https://github.com/gastownhall/beads/blob/main/docs/core-concepts/sync-concepts.md for details and anti-patterns.
<!-- END BEADS CODEX SETUP -->
