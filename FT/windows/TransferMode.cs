namespace FT.Windows;

public enum TransferMode
{
    Server,
    TrustedLan,
    WifiDirect
}

public sealed class ModeOption : ViewModelBase
{
    private bool _available;
    private string _condition = "正在检测…";

    public ModeOption(TransferMode mode, string title, string description)
    {
        Mode = mode;
        Title = title;
        Description = description;
    }

    public TransferMode Mode { get; }
    public string Title { get; }
    public string Description { get; }
    public bool Available { get => _available; set { if (Set(ref _available, value)) Changed(nameof(ConditionColor)); } }
    public string Condition { get => _condition; set => Set(ref _condition, value); }
    public string ConditionColor => Available ? "#FF16834A" : "#FFC53B35";
    public AsyncCommand? EnterCommand { get; set; }
}
