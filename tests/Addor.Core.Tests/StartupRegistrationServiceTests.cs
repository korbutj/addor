using System.Security;
using Addor.Core.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests;

public sealed class StartupRegistrationServiceTests
{
    [Fact]
    public void SetEnabled_True_WritesQuotedPathWithSpaces()
    {
        var store = new FakeRegistryRunKeyStore();
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        var result = service.SetEnabled(true);

        Assert.True(result);
        Assert.Null(service.LastError);
        Assert.Equal(1, store.SetCount);
        Assert.Equal("\"C:\\Program Files\\Addor\\Addor.exe\"", store.GetRawValue(StartupRegistrationService.DefaultValueName));
        Assert.True(service.IsEnabled());
    }

    [Theory]
    [InlineData(@"C:\Program Files\Addor\Addor.exe", "\"C:\\Program Files\\Addor\\Addor.exe\"")]
    [InlineData("\"C:\\Program Files\\Addor\\Addor.exe\"", "\"C:\\Program Files\\Addor\\Addor.exe\"")]
    [InlineData("  \"C:\\Program Files\\Addor\\Addor.exe\"  ", "\"C:\\Program Files\\Addor\\Addor.exe\"")]
    [InlineData(@"  D:\Tools\Addor.exe  ", "\"D:\\Tools\\Addor.exe\"")]
    public void FormatCommandLine_NormalizesQuotingWithoutDoubleQuoting(string input, string expected)
    {
        var formatted = StartupRegistrationService.FormatCommandLine(input);

        Assert.Equal(expected, formatted);
    }

    [Fact]
    public void SetEnabled_True_WithAlreadyQuotedProcessPath_DoesNotDoubleQuote()
    {
        var store = new FakeRegistryRunKeyStore();
        var service = CreateService(store, () => "\"C:\\Program Files\\Addor\\Addor.exe\"");

        var result = service.SetEnabled(true);

        Assert.True(result);
        Assert.Equal("\"C:\\Program Files\\Addor\\Addor.exe\"", store.GetRawValue(StartupRegistrationService.DefaultValueName));
    }

    [Fact]
    public void SetEnabled_False_RemovesExistingRegistryValue()
    {
        var store = new FakeRegistryRunKeyStore();
        store.Seed(StartupRegistrationService.DefaultValueName, "\"C:\\Program Files\\Addor\\Addor.exe\"");
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        var result = service.SetEnabled(false);

        Assert.True(result);
        Assert.Null(service.LastError);
        Assert.Equal(1, store.DeleteCount);
        Assert.Null(store.GetRawValue(StartupRegistrationService.DefaultValueName));
        Assert.False(service.IsEnabled());
    }

    [Fact]
    public void SetEnabled_IsIdempotent_ForEnableAndDisable()
    {
        var store = new FakeRegistryRunKeyStore();
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        Assert.True(service.SetEnabled(true));
        Assert.True(service.SetEnabled(true));
        Assert.Equal(1, store.SetCount);
        Assert.Equal(2, store.GetCount);

        Assert.True(service.SetEnabled(false));
        Assert.True(service.SetEnabled(false));
        Assert.Equal(1, store.DeleteCount);
        Assert.Equal(4, store.GetCount);
    }

    [Fact]
    public void Reconcile_True_EnablesUpdatesAndIsIdempotent()
    {
        var store = new FakeRegistryRunKeyStore();
        var currentPath = @"C:\Program Files\Addor\Addor.exe";
        var service = CreateService(store, () => currentPath);

        // Enables when absent
        Assert.True(service.Reconcile(true));
        Assert.Equal(1, store.SetCount);
        Assert.Equal("\"C:\\Program Files\\Addor\\Addor.exe\"", store.GetRawValue(StartupRegistrationService.DefaultValueName));

        // Idempotent when matching
        Assert.True(service.Reconcile(true));
        Assert.Equal(1, store.SetCount);

        // Updates when unquoted
        store.Seed(StartupRegistrationService.DefaultValueName, @"C:\Program Files\Addor\Addor.exe");
        Assert.True(service.Reconcile(true));
        Assert.Equal(2, store.SetCount);
        Assert.Equal("\"C:\\Program Files\\Addor\\Addor.exe\"", store.GetRawValue(StartupRegistrationService.DefaultValueName));

        // Updates when path changed
        currentPath = @"D:\Apps\Addor\Addor.exe";
        Assert.True(service.Reconcile(true));
        Assert.Equal(3, store.SetCount);
        Assert.Equal("\"D:\\Apps\\Addor\\Addor.exe\"", store.GetRawValue(StartupRegistrationService.DefaultValueName));
    }

    [Fact]
    public void Reconcile_False_RemovesWhenPresentAndIsIdempotentWhenAbsent()
    {
        var store = new FakeRegistryRunKeyStore();
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        // Absent -> no delete
        Assert.True(service.Reconcile(false));
        Assert.Equal(0, store.DeleteCount);

        // Present -> deletes once
        store.Seed(StartupRegistrationService.DefaultValueName, "\"C:\\Program Files\\Addor\\Addor.exe\"");
        Assert.True(service.Reconcile(false));
        Assert.Equal(1, store.DeleteCount);
        Assert.Null(store.GetRawValue(StartupRegistrationService.DefaultValueName));

        // Absent again -> no delete
        Assert.True(service.Reconcile(false));
        Assert.Equal(1, store.DeleteCount);
    }

    [Fact]
    public void IsEnabled_ReflectsPresenceAndIgnoresWhitespaceValues()
    {
        var store = new FakeRegistryRunKeyStore();
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        Assert.False(service.IsEnabled());

        store.Seed(StartupRegistrationService.DefaultValueName, "   ");
        Assert.False(service.IsEnabled());

        store.Seed(StartupRegistrationService.DefaultValueName, "\"C:\\Program Files\\Addor\\Addor.exe\"");
        Assert.True(service.IsEnabled());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SetEnabled_True_WithMissingOrEmptyProcessPath_ReturnsFalseAndDoesNotWrite(string? processPath)
    {
        var store = new FakeRegistryRunKeyStore();
        var service = CreateService(store, () => processPath);

        var result = service.SetEnabled(true);

        Assert.False(result);
        Assert.False(string.IsNullOrWhiteSpace(service.LastError));
        Assert.Equal(0, store.GetCount);
        Assert.Equal(0, store.SetCount);
    }

    [Theory]
    [MemberData(nameof(RegistryExceptions))]
    public void IsEnabled_OnRegistryAccessFailure_ReturnsFalseAndSetsLastError(Exception failure)
    {
        var store = new FakeRegistryRunKeyStore { GetException = failure };
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        var enabled = service.IsEnabled();

        Assert.False(enabled);
        Assert.Equal(failure.Message, service.LastError);
    }

    [Theory]
    [MemberData(nameof(RegistryExceptions))]
    public void SetEnabled_True_OnRegistryFailure_ReturnsFalseAndSetsLastError(Exception failure)
    {
        var store = new FakeRegistryRunKeyStore { SetException = failure };
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        var result = service.SetEnabled(true);

        Assert.False(result);
        Assert.Equal(failure.Message, service.LastError);
    }

    [Theory]
    [MemberData(nameof(RegistryExceptions))]
    public void SetEnabled_False_OnRegistryFailure_ReturnsFalseAndSetsLastError(Exception failure)
    {
        var store = new FakeRegistryRunKeyStore { DeleteException = failure };
        store.Seed(StartupRegistrationService.DefaultValueName, "\"C:\\Program Files\\Addor\\Addor.exe\"");
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        var result = service.SetEnabled(false);

        Assert.False(result);
        Assert.Equal(failure.Message, service.LastError);
    }

    [Theory]
    [MemberData(nameof(RegistryExceptions))]
    public void Reconcile_OnGetFailure_ReturnsFalseAndSetsLastError(Exception failure)
    {
        var store = new FakeRegistryRunKeyStore { GetException = failure };
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        Assert.False(service.Reconcile(true));
        Assert.Equal(failure.Message, service.LastError);

        Assert.False(service.Reconcile(false));
        Assert.Equal(failure.Message, service.LastError);
    }

    [Fact]
    public void LastError_ClearsAfterSubsequentSuccess()
    {
        var store = new FakeRegistryRunKeyStore
        {
            SetException = new UnauthorizedAccessException("Access denied.")
        };
        var service = CreateService(store, () => @"C:\Program Files\Addor\Addor.exe");

        Assert.False(service.SetEnabled(true));
        Assert.Equal("Access denied.", service.LastError);

        store.SetException = null;
        Assert.True(service.SetEnabled(true));
        Assert.Null(service.LastError);
    }

    public static TheoryData<Exception> RegistryExceptions() =>
    [
        new UnauthorizedAccessException("Registry write denied."),
        new SecurityException("Registry permission denied."),
        new IOException("Registry key unavailable."),
        new ObjectDisposedException("RegistryKey")
    ];

    private static StartupRegistrationService CreateService(
        FakeRegistryRunKeyStore store,
        Func<string?> processPathProvider) =>
        new(store, NullLogger<StartupRegistrationService>.Instance, processPathProvider);

    private sealed class FakeRegistryRunKeyStore : IRegistryRunKeyStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public int GetCount { get; private set; }

        public int SetCount { get; private set; }

        public int DeleteCount { get; private set; }

        public Exception? GetException { get; set; }

        public Exception? SetException { get; set; }

        public Exception? DeleteException { get; set; }

        public void Seed(string valueName, string value) => _values[valueName] = value;

        public string? GetRawValue(string valueName) =>
            _values.TryGetValue(valueName, out var value) ? value : null;

        public string? GetValue(string valueName)
        {
            GetCount++;
            if (GetException is not null)
            {
                throw GetException;
            }

            return _values.TryGetValue(valueName, out var value) ? value : null;
        }

        public void SetValue(string valueName, string value)
        {
            SetCount++;
            if (SetException is not null)
            {
                throw SetException;
            }

            _values[valueName] = value;
        }

        public void DeleteValue(string valueName)
        {
            DeleteCount++;
            if (DeleteException is not null)
            {
                throw DeleteException;
            }

            _values.Remove(valueName);
        }
    }
}
