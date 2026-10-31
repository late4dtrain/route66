namespace Route66.Demo.InProcess.Sagas;

// Stored as JSON between saga steps.
public sealed class DinnerSagaState
{
    public string Dish { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ScheduledCheckId { get; set; }
    public int Checks { get; set; }
}