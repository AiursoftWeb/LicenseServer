using Aiursoft.LicenseServer.Models;

namespace Aiursoft.LicenseServer.Configuration;

public class SettingsMap
{
    public const string ProjectName = "ProjectName";
    public const string BrandName = "BrandName";
    public const string BrandHomeUrl = "BrandHomeUrl";
    public const string ProjectLogo = "ProjectLogo";
    public const string AllowUserAdjustNickname = "Allow_User_Adjust_Nickname";
    public const string Icp = "Icp";
    public const string DummyNumber = "DummyNumber";
    public const string DummyChoice = "DummyChoice";

    // Customer Support & AlertCenter Integration
    public const string AlertCenterEnabled = "AlertCenter_Enabled";
    public const string AlertCenterEndpoint = "AlertCenter_Endpoint";
    public const string AlertCenterApiKey = "AlertCenter_ApiKey";
    public const string AlertCenterPublicBaseUrl = "AlertCenter_PublicBaseUrl";
    public const string SupportEscalationHours = "Support_EscalationHours";

    // Paddle Billing (MoR) Integration
    public const string PaddleEnabled = "Paddle_Enabled";
    public const string PaddleEnvironment = "Paddle_Environment";
    public const string PaddleClientToken = "Paddle_ClientToken";
    public const string PaddleApiKey = "Paddle_ApiKey";
    public const string PaddleWebhookSecret = "Paddle_WebhookSecret";
    public const string PaddleProPriceId = "Paddle_ProPriceId";

    public class FakeLocalizer
    {
        public string this[string name] => name;
    }

    private static readonly FakeLocalizer Localizer = new();

    public static readonly List<GlobalSettingDefinition> Definitions = new()
    {
        new GlobalSettingDefinition
        {
            Key = ProjectName,
            Name = Localizer["Project Name"],
            Description = Localizer["The name of the project displayed in the frontend."],
            Type = SettingType.Text,
            DefaultValue = "AnduinOS License Center"
        },
        new GlobalSettingDefinition
        {
            Key = BrandName,
            Name = Localizer["Brand Name"],
            Description = Localizer["The brand name displayed in the footer."],
            Type = SettingType.Text,
            DefaultValue = "AIURSOFT LIMITED"
        },
        new GlobalSettingDefinition
        {
            Key = BrandHomeUrl,
            Name = Localizer["Brand Home URL"],
            Description = Localizer[" The link to the brand's home page."],
            Type = SettingType.Text,
            DefaultValue = "https://www.anduinos.com/"
        },
        new GlobalSettingDefinition
        {
            Key = ProjectLogo,
            Name = Localizer["Project Logo"],
            Description = Localizer["The logo of the project displayed in the navbar and footer. Support jpg, png, svg."],
            Type = SettingType.File,
            DefaultValue = "",
            Subfolder = "project-logo",
            AllowedExtensions = "jpg png svg",
            MaxSizeInMb = 5
        },
        new GlobalSettingDefinition
        {
            Key = AllowUserAdjustNickname,
            Name = Localizer["Allow User Adjust Nickname"],
            Description = Localizer["Allow users to adjust their nickname in the profile management page."],
            Type = SettingType.Bool,
            DefaultValue = "True"
        },
        new GlobalSettingDefinition
        {
            Key = Icp,
            Name = Localizer["ICP Number"],
            Description = Localizer["The ICP license number for China mainland users. Leave empty to hide."],
            Type = SettingType.Text,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = DummyNumber,
            Name = Localizer["Dummy Number"],
            Description = Localizer["A dummy number for testing."],
            Type = SettingType.Number,
            DefaultValue = "0"
        },
        new GlobalSettingDefinition
        {
            Key = DummyChoice,
            Name = Localizer["Dummy Choice"],
            Description = Localizer["A dummy choice for testing."],
            Type = SettingType.Choice,
            DefaultValue = "A",
            ChoiceOptions = new Dictionary<string, string>
            {
                { "A", "Option A" },
                { "B", "Option B" }
            }
        },
        new GlobalSettingDefinition
        {
            Key = AlertCenterEnabled,
            Name = Localizer["AlertCenter Integration Enabled"],
            Description = Localizer["Automatically create, escalate, and update AlertCenter incidents for customer support tickets."],
            Type = SettingType.Bool,
            DefaultValue = "False"
        },
        new GlobalSettingDefinition
        {
            Key = AlertCenterEndpoint,
            Name = Localizer["AlertCenter Endpoint"],
            Description = Localizer["Base URL of the AlertCenter server (e.g., https://alert.aiursoft.com)."],
            Type = SettingType.Text,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = AlertCenterApiKey,
            Name = Localizer["AlertCenter API Key"],
            Description = Localizer["Application API key issued by AlertCenter for this service."],
            Type = SettingType.Secret,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = AlertCenterPublicBaseUrl,
            Name = Localizer["License Server Public Base URL"],
            Description = Localizer["Public base URL of this License Server (e.g., https://license.anduinos.com) used to generate direct ticket links inside AlertCenter incidents."],
            Type = SettingType.Text,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = SupportEscalationHours,
            Name = Localizer["Support SLA Escalation Hours"],
            Description = Localizer["Hours a support ticket may wait unanswered before automatically escalating severity (Standard: sev3 -> sev2, Urgent: sev2 -> sev1). Default is 8."],
            Type = SettingType.Number,
            DefaultValue = "8"
        },
        new GlobalSettingDefinition
        {
            Key = PaddleEnabled,
            Name = Localizer["Paddle Checkout Enabled"],
            Description = Localizer["Enable Paddle Billing (Merchant of Record) checkout and webhook fulfillment for AnduinOS 2 Pro."],
            Type = SettingType.Bool,
            DefaultValue = "False"
        },
        new GlobalSettingDefinition
        {
            Key = PaddleEnvironment,
            Name = Localizer["Paddle Environment"],
            Description = Localizer["Select Sandbox for end-to-end testing or Live for real production payments. Sandbox transactions are strictly isolated from live records."],
            Type = SettingType.Choice,
            DefaultValue = "Sandbox",
            ChoiceOptions = new Dictionary<string, string>
            {
                { "Sandbox", "Sandbox (Test Mode)" },
                { "Live", "Live (Production)" }
            }
        },
        new GlobalSettingDefinition
        {
            Key = PaddleClientToken,
            Name = Localizer["Paddle Client-Side Token"],
            Description = Localizer["Public Paddle.js client-side token (starts with test_ in Sandbox or live_ in Live)."],
            Type = SettingType.Text,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = PaddleApiKey,
            Name = Localizer["Paddle Server API Key"],
            Description = Localizer["Secret server-side API key used to query Paddle transactions and customer details."],
            Type = SettingType.Secret,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = PaddleWebhookSecret,
            Name = Localizer["Paddle Webhook Secret Key"],
            Description = Localizer["Secret signing key from the Paddle webhook destination used to verify Paddle-Signature headers."],
            Type = SettingType.Secret,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = PaddleProPriceId,
            Name = Localizer["Paddle AnduinOS 2 Pro Price ID"],
            Description = Localizer["Paddle Price ID for AnduinOS 2 Pro one-time purchase (e.g., pri_...)."],
            Type = SettingType.Text,
            DefaultValue = ""
        }
    };
}
