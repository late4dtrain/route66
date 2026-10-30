namespace Late4dTrain.Route66.Messaging;

// Gives a message type a stable name on the wire, e.g. [MessageType("com.late4dtrain.dinner.ready.v1")], so renaming
// or moving the .NET type doesn't change the contract. Overrides the naming convention; see MessageTypeNames.
// Not inherited: a derived message is a different message type.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class MessageTypeAttribute : Attribute
{
    public MessageTypeAttribute(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A message type name can't be empty.", nameof(name));
        }

        Name = name;
    }

    public string Name { get; }
}
