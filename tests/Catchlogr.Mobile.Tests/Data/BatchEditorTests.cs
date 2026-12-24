using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.ViewModels;

namespace Catchlogr.Mobile.Tests.Data;

/// <summary>Check the user input before the operation is queued.</summary>
public sealed class BatchEditorTests
{
    /// <summary>Reject partial, impossible and unordered intervals and invalid quantities.</summary>
    [Theory]
    [InlineData("", "09:00", "10:00")]
    [InlineData("0", "09:00", "10:00")]
    [InlineData("-1", "09:00", "10:00")]
    [InlineData("1.5", "09:00", "10:00")]
    [InlineData("2147483648", "09:00", "10:00")]
    [InlineData("2", "", "10:00")]
    [InlineData("2", "09:00", "")]
    [InlineData("2", "09:00", "24:00")]
    [InlineData("2", "11:00", "10:00")]
    [InlineData("2", "10:00", "10:00")]
    public void RejectsInvalidGroup(string quantity, string start, string end)
    {
        var editor = new BatchEditor { Quantity = quantity, Timing = BatchEditor.Interval, FromTime = start, ToTime = end };
        Assert.Throws<TripValidationException>(() => editor.Read());
    }
}
