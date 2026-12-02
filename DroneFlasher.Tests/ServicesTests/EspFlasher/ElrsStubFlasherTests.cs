using DroneFlasher.Infrastructure;
using DroneFlasher.Services.EspFlasher;
using DroneFlasher.Tests.Fakes;

namespace DroneFlasher.Tests.ServicesTests.EspFlasher;

public class ElrsStubFlasherTests
{
    private static ElrsStubFlasher Create(FakeEspRomLink link) => new(new EspRomClient(link, EspRomTimings.Fast));

    private static byte[] Image(int size)
    {
        var rnd = new Random(42);
        byte[] image = new byte[size];
        rnd.NextBytes(image);
        image[0] = 0xE9;
        return image;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(ElrsStubFlasher.BlockSize)]
    [InlineData(ElrsStubFlasher.BlockSize * 3 + 17)]
    public async Task Write_SendsSmallBlocksAndCommits(int size)
    {
        var link = new FakeEspRomLink { ElrsStub = true, MagicValue = 0x1B31506F };
        byte[] image = Image(size);

        var result = await Create(link).WriteAsync("COM1", 420000, image, 0x10000, OperationReporter.Null, OperationReporter.Null);

        Assert.Equal(ElrsStubWriteOutcome.Success, result.Outcome);
        Assert.True(link.StubUsedDeflate);
        Assert.Equal(image, link.StubWritten.ToArray());
        Assert.True(link.StubCommitted);
    }

    [Fact]
    public async Task Write_StubWithoutDeflate_FallsBackToUncompressedBlocks()
    {
        var link = new FakeEspRomLink { ElrsStub = true, StubSupportsDeflate = false };
        byte[] image = Image(ElrsStubFlasher.BlockSize * 3 + 17);

        var result = await Create(link).WriteAsync("COM1", 420000, image, 0x10000, OperationReporter.Null, OperationReporter.Null);

        Assert.Equal(ElrsStubWriteOutcome.Success, result.Outcome);
        Assert.False(link.StubUsedDeflate);
        Assert.Equal(image, link.StubWritten.ToArray());
        Assert.Equal(4, link.StubBlocksReceived);
    }

    [Fact]
    public void ZlibCompress_ProducesValidZlibStream()
    {
        byte[] data = Image(10_000);
        byte[] z = ElrsStubFlasher.ZlibCompress(data);

        Assert.Equal(0x78, z[0]);
        Assert.Equal(0, ((z[0] << 8) | z[1]) % 31); // RFC 1950 header check

        using var zs = new System.IO.Compression.ZLibStream(new MemoryStream(z), System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        zs.CopyTo(output); // also validates the Adler-32 trailer
        Assert.Equal(data, output.ToArray());
    }

    [Fact]
    public async Task Write_DeviceWithoutStubCommands_IsNotApplicable()
    {
        var link = new FakeEspRomLink(); // answers SYNC/READ_REG only

        var result = await Create(link).WriteAsync("COM1", 420000, Image(100), 0x10000, OperationReporter.Null, OperationReporter.Null);

        Assert.Equal(ElrsStubWriteOutcome.NotApplicable, result.Outcome);
    }

    [Fact]
    public async Task Write_SilentDevice_IsNotApplicable()
    {
        var link = new FakeEspRomLink { Dead = true };

        var result = await Create(link).WriteAsync("COM1", 420000, Image(100), 0x10000, OperationReporter.Null, OperationReporter.Null);

        Assert.Equal(ElrsStubWriteOutcome.NotApplicable, result.Outcome);
    }

    [Fact]
    public void Checksum_MatchesEsptool()
    {
        Assert.Equal(0xEFu, ElrsStubFlasher.Checksum([]));
        Assert.Equal((uint)(0xEF ^ 0x01 ^ 0x02), ElrsStubFlasher.Checksum([0x01, 0x02]));
    }
}
