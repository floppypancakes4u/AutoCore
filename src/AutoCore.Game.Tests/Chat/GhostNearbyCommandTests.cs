using AutoCore.Game.Chat;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Chat;

[TestClass]
public class GhostNearbyCommandTests
{
    [TestCleanup]
    public void Cleanup() => GhostNearbyCommandControl.TryToggle = null;

    [TestMethod]
    public void GhostNearby_NoHookInstalled_ReportsUnavailable()
    {
        GhostNearbyCommandControl.TryToggle = null;

        var result = ChatCommandService.Instance.Execute(null, "/ghostnearby");

        Assert.IsTrue(result.Handled);
        StringAssert.Contains(result.Message.ToLowerInvariant(), "unavailable");
    }

    [TestMethod]
    public void GhostNearby_HookInstalled_ReturnsHookMessage()
    {
        GhostNearbyCommandControl.TryToggle = _ => "Ghost vehicle GHOSTGHOST is following coid 101 on route 10.";

        var result = ChatCommandService.Instance.Execute(null, "/ghostNearby");

        Assert.IsTrue(result.Handled);
        Assert.AreEqual("Ghost vehicle GHOSTGHOST is following coid 101 on route 10.", result.Message);
    }

    [TestMethod]
    public void GhostNearby_IsGmGated()
    {
        Assert.IsTrue(ChatAdminGate.IsMutatingCommand("/ghostnearby"));
        Assert.IsTrue(ChatAdminGate.IsMutatingCommand("/ghostNearby"));
    }
}
