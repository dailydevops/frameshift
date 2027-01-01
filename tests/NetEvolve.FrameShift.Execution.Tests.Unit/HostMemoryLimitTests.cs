namespace NetEvolve.FrameShift.Execution.Tests.Unit;

public class HostMemoryLimitTests
{
    private const long MiB = 1L << 20;
    private const long GiB = 1L << 30;

    [Test]
    [Arguments(64 * GiB, 4, 12 * GiB)]
    [Arguments(16 * GiB, 1, 12 * GiB)]
    [Arguments(16 * GiB, 8, 2 * GiB)]
    [Arguments(1 * GiB, 1, 2 * GiB)]
    public async Task Resolve_WithoutTheOption_SharesThreeQuartersOfTheMemoryWithAFloor(
        long available,
        int workers,
        long expected
    ) => _ = await Assert.That(HostMemoryLimit.Resolve(null, available, workers, userLimit: false)).IsEqualTo(expected);

    [Test]
    public async Task Resolve_WithTheOption_TakesItAsMebibytes() =>
        _ = await Assert.That(HostMemoryLimit.Resolve(512, 64 * GiB, 4, userLimit: false)).IsEqualTo(512 * MiB);

    [Test]
    public async Task Resolve_WithZero_SetsNoLimit() =>
        _ = await Assert.That(HostMemoryLimit.Resolve(0, 64 * GiB, 4, userLimit: false)).IsNull();

    [Test]
    [Arguments(null)]
    [Arguments(512)]
    public async Task Resolve_WithALimitOfTheUser_SetsNone(int? option) =>
        _ = await Assert.That(HostMemoryLimit.Resolve(option, 64 * GiB, 4, userLimit: true)).IsNull();
}
