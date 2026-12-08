using Addor.Core.Infrastructure;
using Xunit;

namespace Addor.Core.Tests;

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public async Task TryAcquire_SecondInstanceFails_UntilFirstIsDisposed()
    {
        var mutexName = $@"Local\Addor.Tests.{Guid.NewGuid():N}";

        var firstAcquired = SingleInstanceGuard.TryAcquire(mutexName, out var firstGuard);
        Assert.True(firstAcquired);
        Assert.NotNull(firstGuard);

        var secondAcquiredSameThread = SingleInstanceGuard.TryAcquire(mutexName, out var secondGuardSameThread);
        Assert.False(secondAcquiredSameThread);
        Assert.Null(secondGuardSameThread);

        var secondAcquiredOtherThread = await Task.Run(() =>
        {
            var acquired = SingleInstanceGuard.TryAcquire(mutexName, out var guard);
            guard?.Dispose();
            return acquired;
        });
        Assert.False(secondAcquiredOtherThread);

        firstGuard!.Dispose();

        var reacquired = SingleInstanceGuard.TryAcquire(mutexName, out var thirdGuard);
        Assert.True(reacquired);
        Assert.NotNull(thirdGuard);

        thirdGuard!.Dispose();
    }
}
