using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.IO;

namespace HomeAssistantApps.modules;

public record NotifyAction(
    string Action,
    string Title,
    string? Uri = null,
    bool Destructive = false,
    bool AuthenticationRequired = false,
    string? TextInputButtonTitle = null,
    string? TextInputPlaceholder = null
);

public class Notify(ILogger<Notify> logger, Services services)
{
    public void Alex(string message, string? title = null, string? tag = null,
        NotifyAction[]? actions = null, bool noAction = true, [CallerFilePath] string? callerPath = null)
        => Send("mobile_app_cph2655", message, title, tag, actions, noAction, callerPath);

    public void Julie(string message, string? title = null, string? tag = null,
        NotifyAction[]? actions = null, bool noAction = true, [CallerFilePath] string? callerPath = null)
        => Send("mobile_app_julie_s_pixel_11_pro", message, title, tag, actions, noAction, callerPath);

    public void All(string message, string? title = null, string? tag = null,
        NotifyAction[]? actions = null, bool noAction = true, [CallerFilePath] string? callerPath = null)
        => Send("all", message, title, tag, actions, noAction, callerPath);

    public void Clear(string? tag = null, [CallerFilePath] string? callerPath = null)
    {
        tag ??= Path.GetFileNameWithoutExtension(callerPath);
        All("clear_notification", tag: tag);
    }

    private void Send(string target, string message, string? title, string? tag,
        NotifyAction[]? actions, bool noAction, string? callerPath)
    {
        tag ??= Path.GetFileNameWithoutExtension(callerPath);
        try
        {
            var data = BuildDataObject(tag, actions, noAction);
            
            switch (target)
            {
                case "mobile_app_cph2655":
                    services.Notify.MobileAppCph2655(message, title, data: data);
                    break;
                case "mobile_app_julie_s_pixel_11_pro":
                    services.Notify.MobileAppJulieSPixel11Pro(message, title, data: data);
                    break;
                default:
                    services.Notify.All(message, title, data: data);
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send notification to {Target}", target);
        }
    }

    public static IDisposable OnAction(IHaContext ha, string actionId, Action callback)
    {
        return ha.Events.Filter<MobileAppNotificationActionData>("mobile_app_notification_action")
            .Where(e => e.Data?.Action == actionId)
            .Subscribe(_ => callback());
    }

    private static Dictionary<string, object> BuildDataObject(string? tag, NotifyAction[]? actions, bool noAction)
    {
        var dict = new Dictionary<string, object>
        {
            ["ttl"] = 0,
            ["priority"] = "high"
        };

        if (!string.IsNullOrEmpty(tag))
            dict["tag"] = tag;

        if (noAction)
            dict["clickAction"] = "noAction";

        if (actions is { Length: > 0 })
        {
            dict["actions"] = actions.Select(a => new
            {
                action = a.Action,
                title = a.Title,
                uri = a.Uri,
                destructive = a.Destructive ? "true" : null,
                authenticationRequired = a.AuthenticationRequired ? "true" : null,
                textInputButtonTitle = a.TextInputButtonTitle,
                textInputPlaceholder = a.TextInputPlaceholder
            }).ToArray();
        }

        return dict;
    }
}

public record MobileAppNotificationActionData
{
    [JsonPropertyName("action")] public string? Action { get; init; }
}
