namespace Factory.Engine;

/// <summary>The engine's command line, with its one switch taken out. The configuration reader takes the next argument as the value of a bare <c>--key</c>, so a bare switch left in would swallow <c>--client</c>.</summary>
/// <param name="Settings">The arguments for the configuration readers.</param>
/// <param name="NoPanelStart">True when the engine starts no panel run by itself. A test passes it to keep its panel runs its own.</param>
public sealed record EngineArguments(string[] Settings, bool NoPanelStart)
{
    private const string NoPanelStartSwitch = "--no-panel-start";

    /// <summary>Finds <c>--no-panel-start</c> anywhere on the command line, bare or as <c>--no-panel-start=true</c>.</summary>
    public static EngineArguments Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        bool noPanelStart = false;
        List<string> settings = [];
        foreach (string argument in args)
        {
            if (argument.Equals(NoPanelStartSwitch, StringComparison.OrdinalIgnoreCase))
            {
                noPanelStart = true;
            }
            else if (argument.StartsWith(NoPanelStartSwitch + "=", StringComparison.OrdinalIgnoreCase))
            {
                noPanelStart = bool.TryParse(argument[(NoPanelStartSwitch.Length + 1)..], out bool value) && value;
            }
            else
            {
                settings.Add(argument);
            }
        }

        return new EngineArguments([.. settings], noPanelStart);
    }
}
