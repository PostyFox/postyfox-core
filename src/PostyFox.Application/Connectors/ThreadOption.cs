namespace PostyFox.Application.Connectors;

/// <summary>
/// The per-post "Long posts" choice offered on platforms with <see cref="ConnectorDescriptor.SupportsThreads"/>:
/// a body over the cap is split into a thread instead of being posted (and rejected) whole. See
/// <see cref="Abstractions.RenderRequest.SplitIntoThread"/>.
/// </summary>
public static class ThreadOption
{
    public const string Field = "Thread";
    public const string Split = "split";

    /// <summary>The field's entry in a <see cref="ConnectorDescriptor.PostOptionsSchema"/>, without braces.</summary>
    public const string SchemaField = """
        "Thread": {
            "label": "Long posts",
            "placeholder": "Single post (default)",
            "help": "Splits a post over the character limit into a thread of replies, breaking between paragraphs, sentences or words. Tags and the PostyFox line never add a post: they are left off where they don't fit.",
            "options": [
              {"value":"split","label":"Split into a thread"}
            ]
          }
        """;
}
