namespace KikitanTranslator.Base.Outputs;

public interface IOutput
{
    public void Send(string recognized, string translated, bool final);
    public void SendManual(string recognized, string translated) => Send(recognized, translated, true);
    public void ManualSendFailed() { }
    public bool IsDelayed();
    public bool BuffersInterimsWhileFinalPending => false;
    public object? ReserveFinal(string recognized, bool manual) => null;
    public void CompleteFinal(object? reservation, string recognized, string? translated, bool manual)
    {
        if (translated == null) return;
        if (manual) SendManual(recognized, translated);
        else Send(recognized, translated, true);
    }
}
