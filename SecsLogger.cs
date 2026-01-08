using Secs4Net;
using Secs4Net.Sml;

public class SecsLogger : ISecsGemLogger
{
    private readonly ILogger<SecsLogger> _logger;
    public SecsLogger(ILogger<SecsLogger> logger) => _logger = logger;

    //public void MessageIn(SecsMessage message, int systembyte) =>
    //    _logger.LogInformation($"<-- [In]  {message.S}F{message.F} : {message.Name}");

    //public void MessageOut(SecsMessage message, int systembyte) =>
    //    _logger.LogInformation($"--> [Out] {message.S}F{message.F} : {message.Name}");
    // Inside SecsLogger.cs
    public void MessageIn(SecsMessage message, int systembyte) =>
        _logger.LogInformation("<-- [RECV] {SML}", message.ToSml());

    public void MessageOut(SecsMessage message, int systembyte) =>
        _logger.LogInformation("--> [SEND] {SML}", message.ToSml());

    public void Info(string msg) => _logger.LogInformation(msg);
    public void Warning(string msg) => _logger.LogWarning(msg);
    public void Error(string msg, Exception? ex = null) => _logger.LogError(ex, msg);
}