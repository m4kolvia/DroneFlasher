using System.IO.Ports;

namespace DroneFlasher.Infrastructure.Serial;

public sealed class SerialPortLink : ISerialLink
{
    private readonly SerialPort _port;

    public SerialPortLink(string portName, int baudRate)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = 100,
            WriteTimeout = 2000,
            DtrEnable = false,
            RtsEnable = false,
            ReadBufferSize = 64 * 1024
        };
        _port.Open();
    }

    public void Write(byte[] data)
    {
        _port.Write(data, 0, data.Length);
        _port.BaseStream.Flush();
    }

    public int Read(byte[] buffer, int timeoutMs)
    {
        _port.ReadTimeout = Math.Max(1, timeoutMs);
        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public void DiscardInput()
    {
        try { _port.DiscardInBuffer(); } catch { /* port may be closing */ }
    }

    public void Dispose()
    {
        try { if (_port.IsOpen) _port.Close(); } catch { /* best effort */ }
        _port.Dispose();
    }
}

public sealed class SerialPortLinkFactory : ISerialLinkFactory
{
    public ISerialLink Open(string portName, int baudRate) => new SerialPortLink(portName, baudRate);
}
