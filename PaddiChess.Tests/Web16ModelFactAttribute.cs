using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// A test that runs the deployed Web16 jieqi model. The model is a local runtime asset:
/// it is kept out of the repository and CI never downloads it, so where it is not
/// installed the test is skipped with a reason instead of failing the run.
/// </summary>
public sealed class Web16ModelFactAttribute : FactAttribute
{
    public Web16ModelFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires the Windows inference distribution.";
        else if (!File.Exists(JieqiBoardClassifierWeb16.ModelPath))
            Skip = "Requires the local Web16 model (Assets/Recognition/web16), which is not shipped with the repository.";
    }
}
