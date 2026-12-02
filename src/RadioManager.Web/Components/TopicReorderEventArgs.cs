using Microsoft.AspNetCore.Components;

namespace RadioManager.Web.Components;

[EventHandler("ontopicreorder", typeof(TopicReorderEventArgs))]
public static class EventHandlers { }

public sealed class TopicReorderEventArgs : EventArgs
{
    public long View { get; set; }
    public Guid Source { get; set; }
    public Guid Target { get; set; }
    public bool After { get; set; }
}
