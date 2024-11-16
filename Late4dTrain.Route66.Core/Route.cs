namespace Late4dTrain.Route66;

public class Route<TTransport, TConfigurations>
{
    public IDictionary<TTransport, TConfigurations> Routes { get; set; }
}
