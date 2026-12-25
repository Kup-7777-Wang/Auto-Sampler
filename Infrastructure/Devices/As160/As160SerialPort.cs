using System.IO.Ports;

namespace Autosampler.Infrastructure.Devices.As160;

internal interface IAs160Transport : IDisposable
{
    // A zero count means the read interval expired without receiving bytes.
    int Read(byte[] buffer);
    void Write(byte[] frame);
}

internal sealed class As160SerialPort : IAs160Transport
{
    private readonly SerialPort _port;

    public As160SerialPort(string name)
    {
        _port = new SerialPort(name, 115200, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadBufferSize = As160Frames.BufferSize,
            WriteBufferSize = As160Frames.BufferSize,
            ReadTimeout = 200,
            WriteTimeout = 1000
        };
        try
        {
            _port.Open();
        }
        catch
        {
            _port.Dispose();
            throw;
        }
    }

    public static string[] PortNames() => SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public int Read(byte[] buffer)
    {
        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public void Write(byte[] frame) => _port.Write(frame, 0, frame.Length);

    public void Dispose() => _port.Dispose();
}
