using System.Diagnostics;
using DroneFlasher.Constants;
using DroneFlasher.Infrastructure;
using DroneFlasher.Services.Firmware;
using DroneFlasher.Tests.Fakes;

namespace DroneFlasher.Tests.ServicesTests
{
    public class DfuServiceTests
    {
        private static DfuService CreateService(FakeStm32Dfu device) => new(device, DfuTimings.Fast);

        private static string WriteHex(params (uint Address, byte[] Data)[] segments)
        {
            var lines = new List<string>();
            foreach (var (address, data) in segments)
            {
                lines.Add(Record(0, 0x04, [(byte)(address >> 24), (byte)(address >> 16)]));
                for (int i = 0; i < data.Length; i += 16)
                {
                    int len = Math.Min(16, data.Length - i);
                    lines.Add(Record((ushort)((address & 0xFFFF) + i), 0x00, data.AsSpan(i, len).ToArray()));
                }
            }
            lines.Add(":00000001FF");

            string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.hex");
            File.WriteAllLines(path, lines);
            return path;
        }

        private static string Record(ushort offset, byte type, byte[] data)
        {
            var bytes = new List<byte> { (byte)data.Length, (byte)(offset >> 8), (byte)offset, type };
            bytes.AddRange(data);
            byte checksum = (byte)(-bytes.Sum(b => b) & 0xFF);
            bytes.Add(checksum);
            return ":" + Convert.ToHexString(bytes.ToArray());
        }

        private static byte[] Pattern(int length, int seed) =>
            Enumerable.Range(0, length).Select(i => (byte)((i * 7 + seed) & 0xFF)).ToArray();

        // ------------------------------------------------------------ bootloader entry (unchanged behaviour)

        [Fact]
        public async Task EnterBootloaderAndWaitAsync_DeviceAlreadyPresent_ReturnsTrueImmediately()
        {
            var service = CreateService(new FakeStm32Dfu { Present = true });

            var stopwatch = Stopwatch.StartNew();
            bool result = await service.EnterBootloaderAndWaitAsync(null);
            stopwatch.Stop();

            Assert.True(result);
            Assert.True(stopwatch.ElapsedMilliseconds < 500);
        }

        [Fact]
        public async Task EnterBootloaderAndWaitAsync_CancellationRequested_ThrowsOperationCanceledException()
        {
            var service = CreateService(new FakeStm32Dfu { Present = false });
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(150);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.EnterBootloaderAndWaitAsync(null, null, null, cts.Token));
        }

        // ------------------------------------------------------------ end-to-end flashing

        [Fact]
        public async Task FlashFirmwareAsync_SingleSegment_ErasesWritesVerifiesAndLeavesAtBase()
        {
            var device = new FakeStm32Dfu();
            byte[] image = Pattern(5000, 1); // not a multiple of the 2048 transfer size
            string hex = WriteHex((FakeStm32Dfu.FlashBase, image));

            try
            {
                var outcome = await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);

                Assert.Equal(FirmwareFlashOutcome.Completed, outcome);
                Assert.True(device.MassErased);
                Assert.Equal(image, device.Flash.AsSpan(0, image.Length).ToArray());
                Assert.Equal(FakeStm32Dfu.FlashBase, device.LeftToAddress);
                Assert.False(device.Present);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_MultipleSegments_LeaveJumpsToLowestAddressNotLastSegment()
        {
            // Regression: the old code left DFU with the address pointer still at the last
            // segment, so multi-segment images booted from the wrong address.
            var device = new FakeStm32Dfu();
            byte[] first = Pattern(3000, 2);
            byte[] second = Pattern(1500, 3);
            uint secondAddress = FakeStm32Dfu.FlashBase + 0x20000;
            string hex = WriteHex((FakeStm32Dfu.FlashBase, first), (secondAddress, second));

            try
            {
                await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);

                Assert.Equal(first, device.Flash.AsSpan(0, first.Length).ToArray());
                Assert.Equal(second, device.Flash.AsSpan(0x20000, second.Length).ToArray());
                Assert.Equal(FakeStm32Dfu.FlashBase, device.LeftToAddress);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_DeviceLeftInDnloadIdle_RecoversWithAbort()
        {
            // Regression: a previous interrupted session leaves dfuDNLOAD-IDLE; the old code refused to start.
            var device = new FakeStm32Dfu { State = DfuState.DnloadIdle };
            string hex = WriteHex((FakeStm32Dfu.FlashBase, Pattern(100, 4)));

            try
            {
                var outcome = await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);
                Assert.Equal(FirmwareFlashOutcome.Completed, outcome);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_DeviceInErrorState_RecoversWithClearStatus()
        {
            var device = new FakeStm32Dfu { State = DfuState.Error, Status = DfuStatusCode.ErrUnknown };
            string hex = WriteHex((FakeStm32Dfu.FlashBase, Pattern(100, 5)));

            try
            {
                var outcome = await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);
                Assert.Equal(FirmwareFlashOutcome.Completed, outcome);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_ChipDeafDuringMassErase_KeepsPollingUntilDone()
        {
            var device = new FakeStm32Dfu { StallGetStatusDuringErase = 8 };
            string hex = WriteHex((FakeStm32Dfu.FlashBase, Pattern(100, 6)));

            try
            {
                var outcome = await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);
                Assert.Equal(FirmwareFlashOutcome.Completed, outcome);
                Assert.Equal(0, device.StallGetStatusDuringErase);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_ReadBackMismatch_FailsVerification()
        {
            var device = new FakeStm32Dfu { CorruptOffset = 2100 };
            string hex = WriteHex((FakeStm32Dfu.FlashBase, Pattern(4096, 7)));

            try
            {
                var ex = await Assert.ThrowsAsync<DfuProtocolException>(() =>
                    CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null));

                Assert.Contains("0x08000834", ex.Message);
                Assert.Null(device.LeftToAddress); // never jump into a bad image
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_BootloaderStaysEnumerated_IssuesUsbResetAndCompletes()
        {
            var device = new FakeStm32Dfu { StayAfterLeave = true };
            string hex = WriteHex((FakeStm32Dfu.FlashBase, Pattern(100, 8)));

            try
            {
                // Device disappears after the USB reset, so the outcome is Completed.
                var outcome = await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);
                Assert.Equal(1, device.ResetCount);
                Assert.Equal(FirmwareFlashOutcome.Completed, outcome);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_BootloaderNeverLeaves_ReportsReplugInsteadOfFailing()
        {
            var device = new FakeStm32Dfu { StayAfterLeave = true, IgnoreReset = true };
            string hex = WriteHex((FakeStm32Dfu.FlashBase, Pattern(100, 9)));

            try
            {
                var outcome = await CreateService(device).FlashFirmwareAsync(hex, OperationReporter.Null);
                Assert.Equal(FirmwareFlashOutcome.CompletedNeedsReplug, outcome);
            }
            finally { File.Delete(hex); }
        }

        [Fact]
        public async Task FlashFirmwareAsync_MissingFile_Throws()
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                CreateService(new FakeStm32Dfu()).FlashFirmwareAsync("missing.hex", OperationReporter.Null));
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(2048, 1)]
        [InlineData(2049, 2)]
        [InlineData(5000, 3)]
        public void EnumerateChunks_SplitsIntoTransferSizedBlocksStartingAtBlock2(int length, int expectedBlocks)
        {
            var chunks = DfuService.EnumerateChunks(length, 2048).ToList();

            Assert.Equal(expectedBlocks, chunks.Count);
            Assert.Equal(length, chunks.Sum(c => c.Length));
            if (chunks.Count > 0)
            {
                Assert.Equal((ushort)2, chunks[0].BlockNumber);
                Assert.All(chunks, c => Assert.Equal((c.BlockNumber - 2) * 2048, c.Offset));
            }
        }
    }
}
