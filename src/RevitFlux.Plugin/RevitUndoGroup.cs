using Autodesk.Revit.DB;
using RevitFlux.Core.Execution;

namespace RevitFlux.Plugin;

/// <summary>A Revit transaction group as an undo boundary; reports what Revit actually did.</summary>
internal sealed class RevitUndoGroup : IUndoGroup
{
    private readonly TransactionGroup _group;

    public RevitUndoGroup(TransactionGroup group) => _group = group;

    public bool Commit()
    {
        if (!_group.HasStarted() || _group.HasEnded()) return false;
        return _group.Assimilate() == TransactionStatus.Committed;
    }

    public bool RollBack()
    {
        if (!_group.HasStarted() || _group.HasEnded()) return false;
        return _group.RollBack() == TransactionStatus.RolledBack;
    }
}
