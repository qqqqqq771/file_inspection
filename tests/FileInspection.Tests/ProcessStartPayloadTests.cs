using FileInspection.Monitoring;

namespace FileInspection.Tests;

public class ProcessStartPayloadTests
{
    // 在 Windows 11 (26300) 上实际捕获的 Microsoft-Windows-Kernel-Process ProcessStart v4 负载（cmd.exe）
    private const string CapturedV4 =
        "04270000BC360000000000008DBA90BACB7DDD01CC620000B936000000000000010000000000000002000000010000000101000000000010003000005C004400650076006900630065005C0048006100720064006400690073006B0056006F006C0075006D00650033005C00570069006E0064006F00770073005C00530079007300740065006D00330032005C0063006D0064002E006500780065000000A8150600867B280F0000000000000000";

    [Fact]
    public void ReadsImageNameAfterSidInVersion4()
    {
        byte[] payload = Convert.FromHexString(CapturedV4);
        Assert.Equal(@"\Device\HarddiskVolume3\Windows\System32\cmd.exe", ProcessStartPayload.TryReadImageName(payload, version: 4));
    }

    [Fact]
    public void ReadsVersion1Layout()
    {
        // ProcessID(4) CreateTime(8) ParentProcessID(4) SessionID(4) Flags(4) ImageName
        var payload = new List<byte>(new byte[24]);
        payload.AddRange(System.Text.Encoding.Unicode.GetBytes(@"\Device\HarddiskVolume2\a.exe" + "\0"));
        Assert.Equal(@"\Device\HarddiskVolume2\a.exe", ProcessStartPayload.TryReadImageName(payload.ToArray(), version: 1));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    public void ReturnsNullForMalformedPayload(int version)
    {
        Assert.Null(ProcessStartPayload.TryReadImageName(new byte[10], version));
        Assert.Null(ProcessStartPayload.TryReadImageName(new byte[80], version)); // SID 版本号不是 1 / 字符串为空
    }
}
