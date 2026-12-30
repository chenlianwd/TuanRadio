using AIRadio.Android.UI;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

public sealed class QueueWindowTests
{
    [Theory]
    [InlineData(0, -1, null, 0)]
    [InlineData(25, 24, null, 0)]
    [InlineData(5000, 4890, null, 4880)]
    [InlineData(5000, 4890, 0, 0)]
    [InlineData(5000, 4890, 40, 40)]
    [InlineData(5000, 4999, null, 4960)]
    [InlineData(85, 12, 4900, 80)]
    [InlineData(85, 12, 80, 80)]
    [InlineData(41, 40, null, 40)]
    [InlineData(40, 39, 40, 0)]
    public void LargeQueueUsesOneBoundedWindow(int count, int current, int? requested, int expected)
    {
        var start = RadioTabView.QueueWindowStart(count, current, requested);
        Assert.Equal(expected, start);
        if (current >= 0 && requested == null)
            Assert.InRange(current, start, start + RadioTabView.QueuePageSize - 1);
    }
}
