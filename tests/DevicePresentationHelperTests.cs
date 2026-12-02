using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class DevicePresentationHelperTests
{
    [TestMethod]
    public void ClassifyDeviceIdentifiesCommonHardwareCategories()
    {
        Assert.AreEqual(DeviceCategory.Laptop, DevicePresentationHelper.ClassifyDevice("Lenovo ThinkPad X1 Carbon Gen 12", "work-pc"));
        Assert.AreEqual(DeviceCategory.Laptop, DevicePresentationHelper.ClassifyDevice("Apple MacBookPro18,1", "dev"));
        Assert.AreEqual(DeviceCategory.VirtualMachine, DevicePresentationHelper.ClassifyDevice("QEMU Standard PC (Q35 + ICH9, 2009)", "sandbox"));
        Assert.AreEqual(DeviceCategory.VirtualMachine, DevicePresentationHelper.ClassifyDevice("VMware Virtual Platform", "test-vm"));
        Assert.AreEqual(DeviceCategory.Server, DevicePresentationHelper.ClassifyDevice("Dell Inc. PowerEdge R750", "rack01"));
        Assert.AreEqual(DeviceCategory.Desktop, DevicePresentationHelper.ClassifyDevice("ASUSTeK COMPUTER INC. ProArt X870E-CREATOR WIFI", "studio"));
        Assert.AreEqual(DeviceCategory.Desktop, DevicePresentationHelper.ClassifyDevice(null, null));
    }

    [TestMethod]
    public void GetDisplayNameFollowsFriendlyPriority()
    {
        var withNickname = new LicenseActivation
        {
            Nickname = "Studio Workstation",
            Hostname = "proart-linux",
            MotherboardModel = "ASUSTeK ProArt X870E"
        };
        Assert.AreEqual("Studio Workstation", DevicePresentationHelper.GetDisplayName(withNickname));

        var withHostnameOnly = new LicenseActivation
        {
            Hostname = "thinkpad-x1",
            MotherboardModel = "Lenovo 21KC"
        };
        Assert.AreEqual("thinkpad-x1", DevicePresentationHelper.GetDisplayName(withHostnameOnly));

        var withBoardOnly = new LicenseActivation
        {
            MotherboardModel = "ASUSTeK ProArt X870E"
        };
        Assert.AreEqual("ASUSTeK ProArt X870E", DevicePresentationHelper.GetDisplayName(withBoardOnly));

        Assert.AreEqual("AnduinOS PC", DevicePresentationHelper.GetDisplayName(new LicenseActivation()));
    }

    [TestMethod]
    public void UsageAndEditionHelpersReturnExpectedValues()
    {
        Assert.AreEqual("AnduinOS 2 Pro", DevicePresentationHelper.GetEditionDisplayName("anduinos-pro-2"));
        Assert.AreEqual(0, DevicePresentationHelper.GetUsagePercent(0, 7));
        Assert.AreEqual(43, DevicePresentationHelper.GetUsagePercent(3, 7));
        Assert.AreEqual(100, DevicePresentationHelper.GetUsagePercent(9, 7));

        Assert.AreEqual("bg-success", DevicePresentationHelper.GetUsageBarClass(3, 7));
        Assert.AreEqual("bg-warning", DevicePresentationHelper.GetUsageBarClass(6, 7));
        Assert.AreEqual("bg-danger", DevicePresentationHelper.GetUsageBarClass(7, 7));
    }
}
