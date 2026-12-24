namespace KikitanTranslator.Base.Outputs;

public delegate void OnData(string recognized, string translated, bool final);

public class Custom(
    OnData onData,
    bool isDelayed,
    Action<string, string>? onManualData = null,
    Action? onManualSendFailed = null,
    Func<string, bool, object?>? onReserveFinal = null,
    Action<object?, string, string?, bool>? onCompleteFinal = null) : IOutput
{
    public void Send(string recognized, string translated, bool final) => onData(recognized, translated, final);

    public void SendManual(string recognized, string translated)
    {
        if (onManualData != null) onManualData(recognized, translated);
        else onData(recognized, translated, true);
    }

    public void ManualSendFailed() => onManualSendFailed?.Invoke();

    public bool IsDelayed() => isDelayed;

    public bool BuffersInterimsWhileFinalPending => onReserveFinal != null && onCompleteFinal != null;

    public object? ReserveFinal(string recognized, bool manual) => onReserveFinal?.Invoke(recognized, manual);

    public void CompleteFinal(object? reservation, string recognized, string? translated, bool manual)
    {
        if (onCompleteFinal != null)
        {
            onCompleteFinal(reservation, recognized, translated, manual);
            return;
        }

        if (translated == null) return;
        if (manual) SendManual(recognized, translated);
        else Send(recognized, translated, true);
    }
}
