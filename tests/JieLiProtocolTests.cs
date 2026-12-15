using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Tests;

[TestClass]
public sealed class JieLiProtocolTests
{
    [TestMethod]
    public void H3SVendorIdIsDetectedAsLegacyJieLi()
    {
        Assert.AreEqual(QcyProtocolFamily.JieLiAdv, QcyDeviceModels.DetectFamily(QcyUuids.H3SVendorId));
        Assert.AreSame(QcyDeviceModels.H3S, QcyDeviceModels.FromVendorId(16764));
        Assert.AreEqual(QcyProtocolFamily.Standard, QcyDeviceModels.DetectFamily(QcyUuids.N70AlternateVendorId));
        Assert.AreSame(QcyDeviceModels.H3S, QcyDeviceModels.FromName("QCY H3S"));
        Assert.AreSame(QcyDeviceModels.MeloBudsN70, QcyDeviceModels.FromName("QCY MeloBuds N70"));
        Assert.IsTrue(QcyUuids.IsSupported(16764));
    }

    [TestMethod]
    public void BuildsRcspCommandFrame()
    {
        var packet = JieLiRcsp.BuildPacket(0xFF, 0x05, JieLiRcsp.QcyBlock(0x23, [0x01]));
        CollectionAssert.AreEqual(
            Convert.FromHexString("FEDCBAC0FF0004052301" + "01EF"),
            packet);
    }

    [TestMethod]
    public void ReassemblesSplitAndJoinedFrames()
    {
        var frameA = Convert.FromHexString("FEDCBA00FF000700011703010202EF");
        var frameB = Convert.FromHexString("FEDCBA00C0000200 07EF".Replace(" ", ""));
        var assembler = new JieLiFrameAssembler();
        var stream = new byte[] { 0x00, 0x11 }.Concat(frameA).Concat(frameB).ToArray();

        var frames = new List<JieLiFrame>();
        foreach (var chunk in stream.Chunk(5))
        {
            frames.AddRange(assembler.Push(chunk));
        }

        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(0xFF, frames[0].Opcode);
        Assert.AreEqual((byte)0, frames[0].Status);
        Assert.AreEqual((byte)1, frames[0].Sequence);
        CollectionAssert.AreEqual(new byte[] { 0x17, 0x03, 0x01, 0x02, 0x02 }, frames[0].Payload);
        Assert.AreEqual(0xC0, frames[1].Opcode);
        Assert.AreEqual((byte)7, frames[1].Sequence);
    }

    [TestMethod]
    public void DropsFrameWithBadTrailerAndRecovers()
    {
        var bad = Convert.FromHexString("FEDCBA00C0000200 0700".Replace(" ", ""));
        var good = Convert.FromHexString("FEDCBA00C00002000AEF");
        var frames = new JieLiFrameAssembler().Push(bad.Concat(good).ToArray());
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual((byte)0x0A, frames[0].Sequence);
    }

    [TestMethod]
    public void ParsesAdvInfoIntoQcyCommands()
    {
        // battery L=80 R=80 box=0, key map (left double = previous, right triple = none),
        // in-ear off, sleep on (inverted), noise mode ANC.
        var payload = Convert.FromHexString(
            "0400505000" +
            "070201020202037F" +
            "020802" +
            "020A02" +
            "090B01060000000A0005");

        var commands = JieLiRcsp.ParseAdvInfo(payload);

        var battery = commands.Single(command => command.Opcode == 0x2F);
        CollectionAssert.AreEqual(new byte[] { 80, 80, 0 }, battery.Parameters);
        var keys = commands.Single(command => command.Opcode == 0x2B);
        CollectionAssert.AreEqual(new byte[] { 0x03, 0x02, 0x06, 0x00 }, keys.Parameters);
        CollectionAssert.AreEqual(new byte[] { 0x02 }, commands.Single(command => command.Opcode == 0x06).Parameters);
        CollectionAssert.AreEqual(new byte[] { 0x01 }, commands.Single(command => command.Opcode == 0x10).Parameters);
        CollectionAssert.AreEqual(new byte[] { 0x01 }, commands.Single(command => command.Opcode == JieLiRcsp.AdvNoiseModeOpcode).Parameters);
    }

    [TestMethod]
    public void RoutesSettingsLikeTheOfficialApp()
    {
        var keyWrites = JieLiRcsp.RouteSetting(0x2B, [0x03, 0x02, 0x06, 0x00]);
        Assert.AreEqual(2, keyWrites.Count);
        CollectionAssert.AreEqual(Convert.FromHexString("0402010202"), keyWrites[0].Payload);
        CollectionAssert.AreEqual(Convert.FromHexString("040202037F"), keyWrites[1].Payload);
        Assert.IsTrue(keyWrites.All(write => write.Opcode == JieLiRcsp.SetAdvOpcode));

        var anc = JieLiRcsp.RouteSetting(0x17, [0x01, 0x03, 0x02]).Single();
        Assert.AreEqual(JieLiRcsp.CustomCommandOpcode, anc.Opcode);
        CollectionAssert.AreEqual(Convert.FromHexString("1703010302"), anc.Payload);

        var game = JieLiRcsp.RouteSetting(0x09, [0x01]).Single();
        CollectionAssert.AreEqual(Convert.FromHexString("020502"), game.Payload);
    }

    [TestMethod]
    public void H3SUsesItsOwnAncSceneNumbers()
    {
        var h3s = QcyDeviceModels.H3S;
        CollectionAssert.AreEqual(
            new byte[] { 0x01, 0x03, 0x02 },
            QcyNoiseControlState.Create(QcyNoiseMode.NoiseCancellation, QcyNoiseCancellationMode.Indoor, h3s).ToParameters());
        CollectionAssert.AreEqual(
            new byte[] { 0x01, 0x01, 0x02 },
            QcyNoiseControlState.Create(QcyNoiseMode.NoiseCancellation, QcyNoiseCancellationMode.Noisy, h3s).ToParameters());
        CollectionAssert.AreEqual(
            new byte[] { 0x03, 0x01, 0x04 },
            QcyNoiseControlState.Create(QcyNoiseMode.Transparency, model: h3s).ToParameters());
        CollectionAssert.AreEqual(
            new byte[] { 0x02, 0x00, 0x00 },
            QcyNoiseControlState.Create(QcyNoiseMode.Normal, model: h3s).ToParameters());

        Assert.AreEqual(
            QcyNoiseCancellationMode.Noisy,
            QcyNoiseControlState.Parse([0x01, 0x01, 0x02], h3s)!.CancellationMode);
        // N70 keeps its validated mapping.
        Assert.AreEqual(
            QcyNoiseCancellationMode.Indoor,
            QcyNoiseControlState.Parse([0x01, 0x01, 0x02])!.CancellationMode);
    }

    [TestMethod]
    public void EncodesAndDecodesJieLiEqualizer()
    {
        var preset = JieLiRcsp.SetEqualizer(2);
        CollectionAssert.AreEqual(Convert.FromHexString("FF0C0402" + string.Concat(Enumerable.Repeat("7F", 10))), preset);

        var custom = JieLiRcsp.SetEqualizer(JieLiRcsp.CustomEqualizerMode, [3, -2, 0, 0, 0, 0, 0, 0, 0, 8]);
        CollectionAssert.AreEqual(Convert.FromHexString("FF0C04FF1EEC0000000000000050"), custom);

        var parsed = JieLiRcsp.ParseEqualizer(Convert.FromHexString("FF0C04FF1EEC0000000000000050"));
        Assert.IsNotNull(parsed);
        Assert.AreEqual(0xFF, parsed.Value.Mode);
        CollectionAssert.AreEqual(new double[] { 3, -2, 0, 0, 0, 0, 0, 0, 0, 8 }, parsed.Value.Gains);

        var tenths = JieLiRcsp.ParseEqualizer(Convert.FromHexString("FF05040 2F67F0A".Replace(" ", "")));
        CollectionAssert.AreEqual(new double[] { -1, 0, 1 }, tenths!.Value.Gains);
    }

    [TestMethod]
    public void ParsesTargetInfoVersion()
    {
        Assert.AreEqual("1.2.3.4", JieLiRcsp.ParseTargetVersion(Convert.FromHexString("0201AA03051234")));
    }
}
