namespace SpotiSharpBackend;

public delegate void DataChange(string key, string value);

public static class StorageHandler
{
    private static string _clientId = string.Empty;
    
    public static string ClientId
    {
        get { return _clientId; }
        set
        {
            _clientId = value;
            OnDataChange?.Invoke("clientId", value);
        }
    }
    
    private static string _clientSecret = string.Empty;
    
    public static string ClientSecret
    {
        get { return _clientSecret; }
        set
        {
            _clientSecret = value;
            OnDataChange?.Invoke("clientSecret", value);
        }
    }
    
    private static string _refreshToken = string.Empty;

    public static string RefreshToken
    {
        get { return _refreshToken; }
        set
        {
            _refreshToken = value;
            OnDataChange?.Invoke("refreshToken", value);
        }
    }

    private static bool _isUsingCollaborationHost = false;

    public static bool IsUsingCollaborationHost
    {
        // Collaboration host is disabled for now: hard-off so no session API calls are ever made,
        // regardless of any previously stored value. Restore `_isUsingCollaborationHost` to re-enable.
        get { return false; }
        set
        {
            _isUsingCollaborationHost = value;
            OnDataChange?.Invoke("isUsingCollaborationHost", value ? "1" : "0");
        }
    }
    
    private static string _collaborationHostAddress = string.Empty;

    public static string CollaborationHostAddress
    {
        get { return _collaborationHostAddress; }
        set
        {
            _collaborationHostAddress = value;
            OnDataChange?.Invoke("collaborationHostAddress", value);
        }
    }
    
    private static string _collaborationSession = string.Empty;
    
    public static string CollaborationSession
    {
        get { return _collaborationSession; }
        set
        {
            _collaborationSession = value;
            OnDataChange?.Invoke("collaborationSession", value);
        }
    }
    
    private static string _selectedDeviceId = string.Empty;

    public static string SelectedDeviceId
    {
        get { return _selectedDeviceId; }
        set
        {
            _selectedDeviceId = value;
            OnDataChange?.Invoke("selectedDeviceId", value);
        }
    }

    private static string _cachedDevices = string.Empty;

    public static string CachedDevices
    {
        get { return _cachedDevices; }
        set
        {
            _cachedDevices = value;
            OnDataChange?.Invoke("cachedDevices", value);
        }
    }

    private static string _audiobookshelfServerUrl = string.Empty;

    public static string AudiobookshelfServerUrl
    {
        get { return _audiobookshelfServerUrl; }
        set
        {
            _audiobookshelfServerUrl = value;
            OnDataChange?.Invoke("audiobookshelfServerUrl", value);
        }
    }

    private static string _audiobookshelfApiKey = string.Empty;

    public static string AudiobookshelfApiKey
    {
        get { return _audiobookshelfApiKey; }
        set
        {
            _audiobookshelfApiKey = value;
            OnDataChange?.Invoke("audiobookshelfApiKey", value);
        }
    }

    // Which engine the AudioBookshelf radio page's podcast episodes come from - an either/or choice,
    // not "both": defaults to Spotify so nothing changes for anyone who hasn't opted in.
    private static bool _useAudiobookshelfPodcasts = false;

    public static bool UseAudiobookshelfPodcasts
    {
        get { return _useAudiobookshelfPodcasts; }
        set
        {
            _useAudiobookshelfPodcasts = value;
            OnDataChange?.Invoke("useAudiobookshelfPodcasts", value ? "1" : "0");
        }
    }

    // Limits the AudioBookshelf radio to episodes ShillSkip has finished processing.
    private static bool _processedPodcastsOnly = true;

    public static bool ProcessedPodcastsOnly
    {
        get { return _processedPodcastsOnly; }
        set
        {
            _processedPodcastsOnly = value;
            OnDataChange?.Invoke("processedPodcastsOnly", value ? "1" : "0");
        }
    }

    public static event DataChange OnDataChange;
}