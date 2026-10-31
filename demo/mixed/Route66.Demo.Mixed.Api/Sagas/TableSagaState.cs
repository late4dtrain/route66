namespace Route66.Demo.Mixed.Api.Sagas;

public sealed class TableSagaState
{
    public int Table { get; set; }
    public string Dish { get; set; } = string.Empty;
    public string Drink { get; set; } = string.Empty;
    public bool DrinksReady { get; set; }
    public bool DinnerReady { get; set; }
}