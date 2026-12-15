using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.Tests
{
    public class UtilTests
    {
        [Test]
        [Arguments("0", true, 0L)]
        [Arguments("1024", true, 1024L)]
        [Arguments("2K", true, 2048L)]
        [Arguments("4M", true, 4194304L)]
        [Arguments("8G", true, 8589934592L)]
        [Arguments("16T", true, 17592186044416L)]
        [Arguments("32P", true, 36028797018963968L)]
        [Arguments("7E", true, 8070450532247928832L)]
        [Arguments("8E", false, 0L)]
        [Arguments("-1", false, 0L)]
        [Arguments("-2K", false, 0L)]
        [Arguments("", false, 0L)]
        [Arguments("M", false, 0L)]
        [Arguments("64B", false, 0L)]
        [Arguments("128g", false, 0L)]
        [Arguments("BYTE", false, 0L)]
        [Arguments("32,768", false, 0L)]
        [Arguments("65535MEM", false, 0L)]
        public async Task Parse_DataLimitString_ReturnsBoolLong(string dataLimitString, bool expectedResult, long expectedDataLimit)
        {
            var parseResult = InteractionHelper.TryParseDataLimitString(dataLimitString, out var parsedDataLimit);

            await Assert.That(parseResult).IsEqualTo(expectedResult);
            await Assert.That(parsedDataLimit).IsEqualTo(expectedDataLimit);
        }

        [Test]
        [Arguments(0L, false, false, "0")]
        [Arguments(0L, false, true, "0 B")]
        [Arguments(0L, true, false, "0")]
        [Arguments(0L, true, true, "0 B")]
        [Arguments(1024L, false, false, "1.024 K")]
        [Arguments(2048L, false, true, "2.048 KB")]
        [Arguments(2560L, true, false, "2.5 Ki")]
        [Arguments(4096L, true, true, "4 KiB")]
        [Arguments(4194304L, false, false, "4.194 M")]
        [Arguments(6291456L, false, true, "6.291 MB")]
        [Arguments(8388608L, true, false, "8 Mi")]
        [Arguments(536870912L, true, true, "512 MiB")]
        [Arguments(1073741824L, false, false, "1.074 G")]
        [Arguments(137438953472L, false, true, "137.4 GB")]
        [Arguments(137975824384L, true, false, "128.5 Gi")]
        [Arguments(1098437885952L, true, true, "1023 GiB")]
        [Arguments(1099511627776L, false, false, "1.1 T")]
        [Arguments(140737488355328L, false, true, "140.7 TB")]
        [Arguments(281474976710656L, true, false, "256 Ti")]
        [Arguments(1124800395214848L, true, true, "1023 TiB")]
        [Arguments(1125899906842624L, false, false, "1.126 P")]
        [Arguments(144115188075855872L, false, true, "144.1 PB")]
        [Arguments(288230376151711744L, true, false, "256 Pi")]
        [Arguments(1151795604700004352L, true, true, "1023 PiB")]
        [Arguments(1152921504606846976L, false, false, "1.153 E")]
        [Arguments(2305843009213693952L, false, true, "2.306 EB")]
        [Arguments(4611686018427387904L, true, false, "4 Ei")]
        [Arguments(6917529027641081856L, true, true, "6 EiB")]
        public async Task HumanReadableDataString_FromLong_ToString(long dataInBytes, bool middle_i, bool trailingB, string expectedDataString)
        {
            var dataString = InteractionHelper.HumanReadableDataString(dataInBytes, middle_i, trailingB);

            await Assert.That(dataString).IsEqualTo(expectedDataString);
        }

        [Test]
        public async Task HumanReadableDataString_NegativeValue_Throws()
        {
            await Assert.That(() => InteractionHelper.HumanReadableDataString(-1L)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => InteractionHelper.HumanReadableDataString1000(-1L)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => InteractionHelper.HumanReadableDataString1024(-1L)).Throws<ArgumentOutOfRangeException>();
        }
    }
}