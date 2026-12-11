using DeviceBatteryInfo.ConfigFlow;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.KdeConnect;
using MacroDeck.Sdk.ConfigFlow;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class KdeConnectConfigFlowTests
{
    private const string PhoneId = "dfe3af817c234567965de56990482ba9";
    private const string TabletId = "0123456789abcdef0123456789abcdef";

    private sealed class FakeContext(string? entryTitle = null) : IConfigFlowEntryContext
    {
        public IOAuthSession OAuth => throw new NotSupportedException();

        public string? EntryTitle => entryTitle;
    }

    private sealed class KdeConnectDiscovery(params KdeConnectDeviceCandidate[] devices) : IDeviceDiscovery
    {
        public Task<IReadOnlyList<KdeConnectDeviceCandidate>> ListKdeConnectDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<KdeConnectDeviceCandidate>>(devices);

        public Task<IReadOnlyList<BluetoothDeviceCandidate>> ListBluetoothDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<BluetoothDeviceCandidate>>([]);

        public Task<IReadOnlyList<AndroidDeviceCandidate>> ListAndroidDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<AndroidDeviceCandidate>>([]);

        public Task<IReadOnlyList<DiscoveredHidDevice>> ListHidDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<DiscoveredHidDevice>>([]);
    }

    private static KdeConnectDiscovery PhoneAndTablet() =>
        new(
            new KdeConnectDeviceCandidate(TabletId, "Tab S9", "tablet", ["192.168.2.40:1716"]),
            new KdeConnectDeviceCandidate(PhoneId, "POCO F8 Ultra", "phone", ["192.168.2.91:1716"])
        );

    private static DeviceConfigFlow Flow(
        FakeKdeConnectPairer pairer,
        KdeConnectDiscovery? discovery = null,
        IReadOnlyList<BatterySlot>? current = null
    ) =>
        new(
            discovery ?? PhoneAndTablet(),
            TestModels.Catalog(),
            current ?? [],
            pairer,
            Serilog.Core.Logger.None
        );

    private static async Task<ConfigFlowResult> DetailsAsync(DeviceConfigFlow flow, FakeContext? context = null)
    {
        context ??= new FakeContext();
        await flow.StartAsync(context, CancellationToken.None);
        return await flow.SubmitAsync(
            "basics",
            new Dictionary<string, object?> { ["name"] = "Phone", ["category"] = "kde-connect" },
            context,
            CancellationToken.None
        );
    }

    private static Task<ConfigFlowResult> SubmitAsync(
        DeviceConfigFlow flow,
        string step,
        Dictionary<string, object?>? input = null
    ) => flow.SubmitAsync(step, input ?? [], new FakeContext(), CancellationToken.None);

    [Test]
    public async Task The_details_step_lists_the_devices_found_on_the_network()
    {
        var details = await DetailsAsync(Flow(new FakeKdeConnectPairer()));

        var picker = details.NextStep!.Fields.Single(f => f.Name == "kdeConnectDevice");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(details.NextStep!.StepId, Is.EqualTo("details"));
            Assert.That(picker.Options!.Select(o => o.Value), Is.EqualTo(new[] { TabletId, PhoneId }));
            Assert.That(details.NextStep!.AdvancedFields.Select(f => f.Name), Is.EqualTo(new[] { "kdeConnectHost" }));
            Assert.That(details.NextStep!.Fields.Single(f => f.Name == "kind").DefaultValue, Is.EqualTo("tablet"));
        }
    }

    [Test]
    public async Task Picking_a_device_asks_it_to_pair_and_shows_the_code()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        await DetailsAsync(flow);

        var pair = await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId, ["kind"] = "phone" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pair.Kind, Is.EqualTo(ConfigFlowResultKind.Step));
            Assert.That(pair.NextStep!.StepId, Is.EqualTo("pair"));
            Assert.That(pair.NextStep!.Values.Single().Value, Is.EqualTo("AAAA0001"));
            Assert.That(pairer.Begun.Single().Addresses, Is.EqualTo(new[] { "192.168.2.91:1716" }));
            Assert.That(pairer.Begun.Single().DeviceId, Is.EqualTo(PhoneId));
        }
    }

    [Test]
    public async Task Continue_before_the_device_accepted_stays_on_the_code()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        await DetailsAsync(flow);
        await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId });

        var result = await SubmitAsync(flow, "pair");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
            Assert.That(result.NextStep!.StepId, Is.EqualTo("pair"));
            Assert.That(pairer.Session!.Requests, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task An_expired_request_is_sent_again_with_a_new_code()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        await DetailsAsync(flow);
        await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId });
        pairer.Session!.RequestExpired = true;

        var result = await SubmitAsync(flow, "pair");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
            Assert.That(pairer.Session.Requests, Is.EqualTo(2));
            Assert.That(result.NextStep!.Values.Single().Value, Is.EqualTo("AAAA0002"));
        }
    }

    [Test]
    public async Task An_accepted_pairing_completes_with_the_identity_as_a_secret()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        await DetailsAsync(flow);
        await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId, ["kind"] = "phone" });
        pairer.Session!.State = KdeConnectPairingState.Accepted;

        var result = await SubmitAsync(flow, "pair");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
            Assert.That(result.Values!["type"].Value, Is.EqualTo("kde-connect"));
            Assert.That(result.Values["kdeConnectDevice"].Value, Is.EqualTo(PhoneId));
            Assert.That(result.Values["kdeConnectIdentity"].Value, Is.EqualTo("identity-secret"));
            Assert.That(result.Values["kdeConnectIdentity"].IsSecret, Is.True);
            Assert.That(result.Values["kdeConnectPeerCertificate"].IsSecret, Is.False);
            Assert.That(result.Values["kind"].Value, Is.EqualTo("phone"));
            Assert.That(pairer.Session.Disposed, Is.True);
        }
    }

    [Test]
    public async Task The_icon_follows_the_paired_device_unless_the_user_picked_one()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        var details = await DetailsAsync(flow);
        var shown = (string?)details.NextStep!.Fields.Single(f => f.Name == "kind").DefaultValue;
        await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId, ["kind"] = shown });
        pairer.Session!.State = KdeConnectPairingState.Accepted;

        var result = await SubmitAsync(flow, "pair");

        Assert.That(shown, Is.EqualTo("tablet"));
        Assert.That(result.Values!["kind"].Value, Is.EqualTo("phone"));
    }

    [Test]
    public async Task A_device_that_accepts_while_the_request_is_sent_again_completes()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        await DetailsAsync(flow);
        await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId });
        pairer.Session!.RequestExpired = true;
        pairer.Session.AcceptedWhileAskingAgain = true;

        var result = await SubmitAsync(flow, "pair");

        Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
    }

    [TestCase(KdeConnectPairingState.Rejected)]
    [TestCase(KdeConnectPairingState.Lost)]
    public async Task A_declined_or_lost_request_goes_back_to_the_device_list(KdeConnectPairingState state)
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer);
        await DetailsAsync(flow);
        await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId });
        pairer.Session!.State = state;

        var result = await SubmitAsync(flow, "pair");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
            Assert.That(result.NextStep!.StepId, Is.EqualTo("details"));
            Assert.That(pairer.Session.Disposed, Is.True);
        }
    }

    [Test]
    public async Task An_unreachable_device_stays_on_the_device_list_with_an_error()
    {
        var pairer = new FakeKdeConnectPairer { Unreachable = true };
        var flow = Flow(pairer);
        await DetailsAsync(flow);

        var result = await SubmitAsync(flow, "details", new() { ["kdeConnectDevice"] = PhoneId });

        Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
        Assert.That(result.NextStep!.StepId, Is.EqualTo("details"));
    }

    [Test]
    public async Task Without_devices_on_the_network_the_address_is_typed_and_used_as_is()
    {
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(pairer, new KdeConnectDiscovery());

        var details = await DetailsAsync(flow);
        var pair = await SubmitAsync(flow, "details", new() { ["kdeConnectHost"] = " 192.168.2.91 " });
        pairer.Session!.State = KdeConnectPairingState.Accepted;
        var result = await SubmitAsync(flow, "pair");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(details.NextStep!.Fields.Select(f => f.Name), Is.EqualTo(new[] { "kdeConnectHost", "kind" }));
            Assert.That(pair.NextStep!.StepId, Is.EqualTo("pair"));
            Assert.That(pairer.Begun.Single().Addresses, Is.EqualTo(new[] { "192.168.2.91" }));
            Assert.That(pairer.Begun.Single().DeviceId, Is.Null);
            Assert.That(result.Values!["kdeConnectHost"].Value, Is.EqualTo("192.168.2.91"));
        }
    }

    [Test]
    public async Task Nothing_found_and_nothing_typed_is_a_field_error()
    {
        var flow = Flow(new FakeKdeConnectPairer(), new KdeConnectDiscovery());
        await DetailsAsync(flow);

        var result = await SubmitAsync(flow, "details");

        Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
        Assert.That(result.FieldErrors, Does.ContainKey("kdeConnectHost"));
    }

    [Test]
    public async Task Editing_a_paired_device_keeps_its_pairing_without_asking_again()
    {
        var saved = new KdeConnectPairing(PhoneId, null, "saved-identity", "saved-certificate");
        var pairer = new FakeKdeConnectPairer();
        var flow = Flow(
            pairer,
            new KdeConnectDiscovery(),
            [new BatterySlot("phone", "Phone", BatterySourceKind.Phone, DeviceType.KdeConnect, KdeConnect: saved)]
        );
        var context = new FakeContext("Phone");

        var details = await DetailsAsync(flow, context);
        var result = await flow.SubmitAsync("details", new Dictionary<string, object?>(), context, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(details.NextStep!.Fields.Single(f => f.Name == "kdeConnectDevice").Options!.Single().Value, Is.EqualTo(PhoneId));
            Assert.That(result.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
            Assert.That(pairer.Begun, Is.Empty);
            Assert.That(result.Values!["kdeConnectIdentity"].Value, Is.EqualTo("saved-identity"));
            Assert.That(result.Values["kdeConnectIdentity"].IsSecret, Is.True);
        }
    }
}
