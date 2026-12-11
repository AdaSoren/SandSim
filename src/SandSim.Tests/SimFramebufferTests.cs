using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

public class SimFramebufferTests
{
    [Fact]
    public void NewFramebuffer_HasExpectedLength()
    {
        var fb = new SimFramebuffer(8, 4);
        Assert.Equal(8 * 4 * 4, fb.Pixels.Length);
        Assert.Equal(8 * 4, fb.Stride);
    }
}
