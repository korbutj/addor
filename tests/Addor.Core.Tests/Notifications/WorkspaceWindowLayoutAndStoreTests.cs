using System.Text.Json;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Notifications;

public sealed class WorkspaceWindowLayoutAndStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-ws-store-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "workspace-window-state.json");

    [Fact]
    public void AppPaths_ExposesDefaultWorkspaceWindowStateFilePath()
    {
        Assert.EndsWith(
            Path.Combine("addor", "workspace-window-state.json"),
            AppPaths.DefaultWorkspaceWindowStateFilePath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CalculateBounds_WithNoSavedState_CentersDefaultSizeInWorkArea()
    {
        var bounds = WorkspaceWindowLayoutCalculator.CalculateBounds(0, 0, 1920, 1040);

        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultWidth, bounds.Width);
        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultHeight, bounds.Height);
        Assert.Equal(410, bounds.Left);
        Assert.Equal(160, bounds.Top);
        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultListPaneWidth, bounds.ListPaneWidth);
    }

    [Fact]
    public void CalculateBounds_ClampsOffScreenMonitorAndHighDpiSmallWorkArea()
    {
        // Saved on a disconnected secondary monitor to the right and bottom, with oversized dimensions.
        var saved = new WorkspaceWindowState
        {
            Left = 2600,
            Top = 1400,
            Width = 1500,
            Height = 950,
            ListPaneWidth = 1200
        };

        // High-DPI laptop screen work area (e.g. 1280x680 DIPs)
        var bounds = WorkspaceWindowLayoutCalculator.CalculateBounds(0, 0, 1280, 680, saved);

        Assert.Equal(1280, bounds.Width);
        Assert.Equal(680, bounds.Height);
        Assert.Equal(0, bounds.Left);
        Assert.Equal(0, bounds.Top);
        Assert.Equal(1280 - WorkspaceWindowLayoutCalculator.MinDetailPaneWidth, bounds.ListPaneWidth);
    }

    [Fact]
    public void CalculateBounds_EnforcesMinimumSizeAndNegativeOriginMonitorClamping()
    {
        var saved = new WorkspaceWindowState
        {
            Left = -2500,
            Top = -400,
            Width = 300,
            Height = 200,
            ListPaneWidth = 50
        };

        // Left-side secondary monitor at (-1920, 0, 1920, 1040)
        var bounds = WorkspaceWindowLayoutCalculator.CalculateBounds(-1920, 0, 1920, 1040, saved);

        Assert.Equal(WorkspaceWindowLayoutCalculator.MinWidth, bounds.Width);
        Assert.Equal(WorkspaceWindowLayoutCalculator.MinHeight, bounds.Height);
        Assert.Equal(-1920, bounds.Left);
        Assert.Equal(0, bounds.Top);
        Assert.Equal(WorkspaceWindowLayoutCalculator.MinListPaneWidth, bounds.ListPaneWidth);
    }

    [Fact]
    public void Load_WhenFileMissing_ReturnsDefaultsWithoutCreatingFile()
    {
        var store = new JsonWorkspaceWindowStateStore(StatePath);

        var loaded = store.Load();

        Assert.Null(loaded.Left);
        Assert.Null(loaded.Top);
        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultWidth, loaded.Width);
        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultHeight, loaded.Height);
        Assert.False(loaded.IsMaximized);
        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultListPaneWidth, loaded.ListPaneWidth);
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsStateAtomically()
    {
        var store = new JsonWorkspaceWindowStateStore(StatePath, NullLogger<JsonWorkspaceWindowStateStore>.Instance);
        var state = new WorkspaceWindowState
        {
            Left = 120,
            Top = 80,
            Width = 1280,
            Height = 820,
            IsMaximized = true,
            ListPaneWidth = 420
        };

        store.Save(state);

        Assert.True(File.Exists(StatePath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        using (var doc = JsonDocument.Parse(File.ReadAllText(StatePath)))
        {
            Assert.Equal(JsonWorkspaceWindowStateStore.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        }

        var reloaded = new JsonWorkspaceWindowStateStore(StatePath).Load();
        Assert.Equal(state, reloaded);
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("null")]
    [InlineData("{\"schemaVersion\": 0, \"state\": {}}")]
    [InlineData("{\"schemaVersion\": 99, \"state\": {}}")]
    [InlineData("{\"schemaVersion\": 1}")]
    public void Load_WhenCorruptOrInvalid_BacksUpFileAndReturnsDefaults(string content)
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(StatePath, content);

        var store = new JsonWorkspaceWindowStateStore(StatePath, NullLogger<JsonWorkspaceWindowStateStore>.Instance);
        var loaded = store.Load();

        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultWidth, loaded.Width);
        Assert.Equal(WorkspaceWindowLayoutCalculator.DefaultHeight, loaded.Height);
        Assert.False(File.Exists(StatePath));

        var backups = Directory.GetFiles(_tempDir, "workspace-window-state.json.corrupt.*.bak");
        Assert.Single(backups);
        Assert.Equal(content, File.ReadAllText(backups[0]));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
