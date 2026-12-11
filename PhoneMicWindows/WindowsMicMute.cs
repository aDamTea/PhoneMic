// PhoneMic for Windows - two-way link between the phone's mute and the Windows mute of the virtual microphone.

using NAudio.CoreAudioApi;

namespace PhoneMic;

/// <summary>
/// Keeps the Windows mute of the virtual microphone and the phone's mute the same. Muting the microphone in
/// Windows (Sound settings, a keyboard's microphone key, a Stream Deck) mutes the phone, and muting the phone
/// from PhoneMic shows as a muted microphone in Windows. The microphone is the recording side of the
/// virtual cable the phone is played into (the same sound card, by its name).
/// </summary>
internal sealed class WindowsMicMute : IDisposable
{
    /// <summary>
    /// Kept alive with the device: Core Audio notifications stop when the enumerator is released.
    /// </summary>
    private readonly MMDeviceEnumerator _enumerator;
    /// <summary>
    /// The recording side of the virtual cable.
    /// </summary>
    private readonly MMDevice _microphone;
    /// <summary>
    /// Called with the new mute state when Windows reports a change.
    /// </summary>
    private readonly Action<bool> _changed;

    /// <summary>
    /// Starts listening for volume and mute notifications of <paramref name="microphone"/>.
    /// </summary>
    private WindowsMicMute(MMDeviceEnumerator enumerator, MMDevice microphone, Action<bool> changed)
    {
        _enumerator = enumerator;
        _microphone = microphone;
        _changed = changed;
        _microphone.AudioEndpointVolume.OnVolumeNotification += OnNotification;
    }

    /// <summary>The microphone's name, for the log.</summary>
    public string Name => _microphone.FriendlyName;

    /// <summary>
    /// Finds the recording side of the cable PhoneMic plays into. Null when there is none (the sound goes to
    /// ordinary speakers, or the cable has no recording side). <paramref name="changed"/> is called on a
    /// Windows audio thread whenever the microphone's mute changes.
    /// </summary>
    public static WindowsMicMute? Attach(string outputDeviceId, Action<bool> changed)
    {
        var enumerator = new MMDeviceEnumerator();
        try
        {
            string card;
            using (var output = enumerator.GetDevice(outputDeviceId))
                card = output.DeviceFriendlyName;
            MMDevice? match = null;
            foreach (var capture in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                if (match == null && capture.DeviceFriendlyName == card) match = capture;
                else capture.Dispose();
            }
            if (match != null) return new WindowsMicMute(enumerator, match, changed);
        }
        catch (Exception ex)
        {
            Log.Write("Windows microphone mute: " + ex.Message);
        }
        enumerator.Dispose();
        return null;
    }

    /// <summary>The Windows mute of the virtual microphone.</summary>
    public bool Muted
    {
        get
        {
            try
            {
                return _microphone.AudioEndpointVolume.Mute;
            }
            catch
            {
                return false;
            }
        }
        set
        {
            try
            {
                if (_microphone.AudioEndpointVolume.Mute != value) _microphone.AudioEndpointVolume.Mute = value;
            }
            catch (Exception ex)
            {
                Log.Write("setting the Windows microphone mute: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Core Audio reports a volume or mute change (also our own): passes the mute state on.
    /// </summary>
    private void OnNotification(AudioVolumeNotificationData data) => _changed(data.Muted);

    /// <summary>
    /// Stops listening and releases the Core Audio objects.
    /// </summary>
    public void Dispose()
    {
        try { _microphone.AudioEndpointVolume.OnVolumeNotification -= OnNotification; } catch { }
        try { _microphone.Dispose(); } catch { }
        try { _enumerator.Dispose(); } catch { }
    }
}
