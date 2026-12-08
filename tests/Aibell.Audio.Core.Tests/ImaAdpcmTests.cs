namespace Aibell.Audio.Core.Tests;

public class ImaAdpcmTests
{
    private static readonly int[] Codes = [7, 7, 0, 8, 15, 4, 1, 2];

    [Test]
    public void ShiftedSum_FollowsTheRecommendedPractice()
    {
        // step/8 + step + step/2 + step/4, each rounded down (worked through in WavAdpcmTests and AiffIma4Tests).
        ImaAdpcm state = new(1000, 0);
        Assert.That(Codes.Select(state.Decode), Is.EqualTo(new short[] { 1011, 1041, 1045, 1042, 990, 1057, 1084, 1125 }));
    }

    [Test]
    public void ExactRounding_RoundsTheDifferenceOnce()
    {
        ImaAdpcm state = new(1000, 0);
        Assert.That(Codes.Select(state.DecodeExact), Is.EqualTo(new short[] { 1013, 1043, 1047, 1044, 992, 1059, 1086, 1127 }));
    }

    [Test]
    public void PredictorAndStepIndex_StayInRange()
    {
        ImaAdpcm up = new(32000, 88);
        Assert.That((up.Decode(7), up.StepIndex), Is.EqualTo(((short)32767, 88)));
        // Step 32767, code 15: 15 · 32767 >> 3 = 61438 below −32760 clamps to −32768.
        ImaAdpcm down = new(-32760, 88);
        Assert.That((down.DecodeExact(15), down.StepIndex), Is.EqualTo(((short)-32768, 88)));
        // Code 3 lowers the index by one: from 0 it stays 0.
        ImaAdpcm low = new(0, 0);
        Assert.That((low.Decode(3), low.StepIndex), Is.EqualTo(((short)(7 / 8 + 3 + 1), 0)));
        Assert.That(new ImaAdpcm(0, 200).StepIndex, Is.EqualTo(88));
        Assert.That(new ImaAdpcm(0, -3).StepIndex, Is.Zero);
    }
}
