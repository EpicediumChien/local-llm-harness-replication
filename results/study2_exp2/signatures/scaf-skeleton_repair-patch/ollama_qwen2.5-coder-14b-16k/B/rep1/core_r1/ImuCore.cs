<<<<<<< SEARCH
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _currentConnection.Dispose();
            _currentConnection = null;
            _isWarningVisible = true;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextTickTime = now + _options.DetectWindow;
        _backoffTime = _options.InitialBackoff;
        _connectedPort = null;
        _isWarningVisible = true;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
=======
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _currentConnection?.Dispose();
            _currentConnection = null;
            _isWarningVisible = true;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextTickTime = now + _options.DetectWindow;
        _backoffTime = _options.InitialBackoff;
        _connectedPort = null;
        _isWarningVisible = true;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
