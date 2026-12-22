using NexusMods.HyperDuck;
using NexusMods.Native;
using NexusMods.Sdk.Games;

namespace NexusMods.DataModel.Synchronizer.DbFunctions;

/// <summary>
/// <c>path_key(path)</c>: equal for two paths that <see cref="GamePath"/> treats as the same, which ignores case. Use
/// it to group or join paths; the sync planner matches files by the same key.
/// </summary>
public class PathKeyScalar : AScalarFunction
{
    public override void Setup()
    {
        SetName("path_key");
        AddParameter<string>();
        SetReturnType<string>();
    }

    public override void Execute(ReadOnlyChunk chunk, WritableVector vector)
    {
        var readVector = chunk.GetVector(0);
        var elements = readVector.GetData<StringElement>();
        var mask = readVector.GetValidityMask();
        var outputMask = vector.GetValidityMask();
        var buffer = new byte[512];

        for (var row = 0; row < elements.Length; row++)
        {
            if (!mask.IsValid((ulong)row))
            {
                outputMask[(ulong)row] = false;
                continue;
            }

            vector.WriteUtf8((ulong)row, LilypadCore.PathKey(elements[row].GetSpan(), ref buffer));
        }
    }
}
