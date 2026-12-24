using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class BuiltInNodeRegistry : INodeRegistry
{
    private readonly Dictionary<string, INodeHandler> _handlers = new(StringComparer.Ordinal);
    private readonly List<NodeDefinition> _definitions = [];

    public BuiltInNodeRegistry()
    {
        Register(new StartNodeHandler());
        Register(new IfNodeHandler());
        Register(new WhileNodeHandler());
        Register(new ForNodeHandler());
        Register(new DelayNodeHandler());
        Register(new WaitUntilNodeHandler());
        Register(new SetVariableNodeHandler());
        Register(new LogNodeHandler());
        Register(new InteractNpcNodeHandler());
        Register(new TalkAdvanceNodeHandler());
        Register(new SelectMenuNodeHandler());
        Register(new SelectYesNoNodeHandler());
        Register(new LeveActionNodeHandler());
        Register(new HandOverItemNodeHandler());
        Register(new CloseAddonsNodeHandler());
    }

    public void Register(INodeHandler handler)
    {
        _handlers[handler.TypeId] = handler;
        _definitions.RemoveAll(d => string.Equals(d.TypeId, handler.TypeId, StringComparison.Ordinal));
        _definitions.Add(handler.Definition);
    }

    public bool TryGet(string typeId, out INodeHandler handler) => _handlers.TryGetValue(typeId, out handler!);

    public IReadOnlyList<NodeDefinition> GetDefinitions() => _definitions;
}
