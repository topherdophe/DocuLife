using System.Net.NetworkInformation;

namespace DocuLife.Sync.Engine;

public interface INetworkStatusProvider
{
    bool IsOnline { get; }
    event EventHandler<bool>? OnlineChanged;
}

public sealed class SystemNetworkStatusProvider : INetworkStatusProvider, IDisposable
{
    private bool _isOnline;
    private bool _disposed;

    public SystemNetworkStatusProvider()
    {
        _isOnline = NetworkInterface.GetIsNetworkAvailable();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public bool IsOnline => _isOnline;

    public event EventHandler<bool>? OnlineChanged;

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        bool online = e.IsAvailable;
        if (_isOnline == online)
        {
            return;
        }

        _isOnline = online;
        OnlineChanged?.Invoke(this, online);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
    }
}
