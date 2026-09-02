namespace ServerTransfer.Windows.Prototype
{
    public sealed class AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) : FT.Windows.AsyncCommand(execute, canExecute);
}

namespace TrustedLanTransfer.Windows.Prototype
{
    public sealed class AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) : FT.Windows.AsyncCommand(execute, canExecute);
}

namespace WifiDirectTransfer.Windows.Prototype
{
    public sealed class AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) : FT.Windows.AsyncCommand(execute, canExecute);
}
