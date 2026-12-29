using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace LumiaView;

/// <summary>Makes this PC a Bluetooth speaker for a paired phone. The USB link carries no sound.</summary>
internal sealed class BluetoothSound : IDisposable
{
    private AudioPlaybackConnection? _connection;

    /// <summary>The phone chosen by the user, or null.</summary>
    public string? Phone { get; private set; }
    public string? PhoneId { get; private set; }
    /// <summary>False while the phone is away; it may come back by itself.</summary>
    public bool Playing => _connection?.State == AudioPlaybackConnectionState.Opened;

    /// <summary>Raised on any thread.</summary>
    public event Action? Changed;

    /// <summary>Paired phones that can play through this PC, Lumias first.</summary>
    public static async Task<List<(string Id, string Name)>> FindPhones()
    {
        var found = await DeviceInformation.FindAllAsync(AudioPlaybackConnection.GetDeviceSelector());
        return found.Select(d => (d.Id, d.Name)).OrderBy(d => d.Name.Contains("Lumia", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(d => d.Name).ToList();
    }

    /// <summary>Throws IOException with a reason if the phone can't be reached.</summary>
    public async Task Connect(string id, string name)
    {
        Disconnect();
        var connection = AudioPlaybackConnection.TryCreateFromId(id) ?? throw new IOException($"{name} can't play sound through this PC.");
        connection.StateChanged += (_, _) => Changed?.Invoke();
        (_connection, Phone, PhoneId) = (connection, name, id);
        try
        {
            await connection.StartAsync();
            var result = await connection.OpenAsync();
            if (_connection != connection) return; // disconnected in the meantime
            if (result.Status != AudioPlaybackConnectionOpenResultStatus.Success)
                throw new IOException(result.Status switch
                {
                    AudioPlaybackConnectionOpenResultStatus.RequestTimedOut => $"{name} didn't answer. Turn on Bluetooth on the phone and try again.",
                    AudioPlaybackConnectionOpenResultStatus.DeniedBySystem => "Windows didn't allow the Bluetooth sound connection.",
                    _ => $"The Bluetooth sound connection to {name} failed.",
                });
        }
        catch
        {
            if (_connection == connection) Disconnect();
            throw;
        }
        Changed?.Invoke();
    }

    public void Disconnect()
    {
        var connection = _connection;
        (_connection, Phone, PhoneId) = (null, null, null);
        connection?.Dispose();
        Changed?.Invoke();
    }

    public void Dispose() => Disconnect();
}
