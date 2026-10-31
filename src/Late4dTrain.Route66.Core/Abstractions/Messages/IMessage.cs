namespace Late4dTrain.Route66.Abstractions.Messages;

// Messages carry only their own data. The message id, correlation id and causation id travel alongside them: on the
// handler's context for Direct messages, and as CloudEvents attributes on a broker.
public interface IMessage
{
}
