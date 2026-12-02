namespace DroneFlasher.Infrastructure.Serial;

/// <summary>
/// Minimal byte-level serial abstraction so binary protocols (ESP ROM SLIP)
/// can be unit-tested without hardware.
/// </summary>
public interface ISerialLink : IDisposable
{
    void Write(byte[] data);

    /// <summary>Reads up to <paramref name="buffer"/>.Length bytes; returns 0 on timeout.</summary>
    int Read(byte[] buffer, int timeoutMs);

    void DiscardInput();
}

public interface ISerialLinkFactory
{
    ISerialLink Open(string portName, int baudRate);
}
