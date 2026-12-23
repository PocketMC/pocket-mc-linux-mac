namespace PocketMC.Tests;

// The real desktop has one dispatcher. Avalonia resource dictionaries, visual
// property inheritance and dispatcher jobs share process-wide state; unrelated
// process, adapter and network contract tests remain parallel.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AvaloniaControlCollection
{
    public const string Name = "Avalonia visual and dispatcher state";
}
