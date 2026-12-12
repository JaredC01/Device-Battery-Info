using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.KdeConnect;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using Serilog;

namespace DeviceBatteryInfo.ConfigFlow;

internal sealed class DeviceConfigFlow(
    IDeviceDiscovery discovery,
    DeviceModelCatalog models,
    IReadOnlyList<BatterySlot> currentDevices,
    IKdeConnectPairer kdeConnect,
    ILogger logger
) : IConfigFlow
{
    private const string StepBasics = "basics";
    private const string StepOther = "other";
    private const string StepDetails = "details";
    private const string StepPair = "pair";

    private const string AddingADeviceDocUrl =
        "https://github.com/PyFlat-JR/Device-Battery-Info/blob/main/docs/adding-a-device.md";

    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromSeconds(5);

    private static readonly (BatterySourceKind Kind, LocalizedText Label)[] KindOptions =
    [
        (BatterySourceKind.Phone, Strings.ConfigFlow.Device.Kind.Options.Phone()),
        (BatterySourceKind.Tablet, Strings.ConfigFlow.Device.Kind.Options.Tablet()),
        (BatterySourceKind.Headset, Strings.ConfigFlow.Device.Kind.Options.Headset()),
        (BatterySourceKind.VrHeadset, Strings.ConfigFlow.Device.Kind.Options.VrHeadset()),
        (BatterySourceKind.Earbuds, Strings.ConfigFlow.Device.Kind.Options.Earbuds()),
        (BatterySourceKind.Speaker, Strings.ConfigFlow.Device.Kind.Options.Speaker()),
        (BatterySourceKind.Mouse, Strings.ConfigFlow.Device.Kind.Options.Mouse()),
        (BatterySourceKind.Keyboard, Strings.ConfigFlow.Device.Kind.Options.Keyboard()),
        (BatterySourceKind.Controller, Strings.ConfigFlow.Device.Kind.Options.Controller()),
        (BatterySourceKind.Pen, Strings.ConfigFlow.Device.Kind.Options.Pen()),
        (BatterySourceKind.Other, Strings.ConfigFlow.Device.Kind.Options.Other()),
    ];

    private readonly Dictionary<string, string?> _draft = new(StringComparer.Ordinal);
    private IReadOnlyList<KdeConnectDeviceCandidate> _kdeConnectDevices = [];
    private IKdeConnectPairingSession? _pairing;
    private KdeConnectPairing? _paired;
    private string? _pairedType;
    private string? _guessedKind;

    public Task<ConfigFlowResult> StartAsync(
        IConfigFlowContext context,
        CancellationToken cancellationToken
    )
    {
        var editing = FindEditing(context);
        if (editing is not null)
        {
            SeedDraftFrom(editing);
        }

        logger.Information(
            "Device config started (editing={Editing}).",
            editing?.DisplayName ?? "<new>"
        );
        return Task.FromResult(ConfigFlowResult.Step(BuildBasicsStep(editing)));
    }

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> input,
        IConfigFlowContext context,
        CancellationToken cancellationToken
    )
    {
        Merge(input);

        var editing = FindEditing(context);
        var name =
            Draft(DeviceConfigKeys.Name)
            ?? (context as IConfigFlowEntryContext)?.EntryTitle
            ?? string.Empty;
        _draft[DeviceConfigKeys.Name] = name;
        var type = ResolveType();

        switch (stepId)
        {
            case StepBasics:
            {
                if (name.Length == 0)
                {
                    return ConfigFlowResult.Error(
                        BuildBasicsStep(editing),
                        Strings.ConfigFlow.Device.FixFields(),
                        new Dictionary<string, LocalizedText>
                        {
                            [DeviceConfigKeys.Name] = MacroDeckStrings.Validation.Required(
                                Strings.ConfigFlow.Device.Name.Label()
                            ),
                        }
                    );
                }

                if (Draft(DeviceConfigKeys.Category) == DeviceConfigKeys.CategoryOther)
                {
                    return ConfigFlowResult.Step(BuildOtherStep(editing));
                }

                return type == DeviceType.System
                    ? Complete(name, type)
                    : ConfigFlowResult.Step(
                        await BuildDetailsStepAsync(name, type, editing, cancellationToken)
                    );
            }

            case StepOther:
            {
                var brand = Draft(DeviceConfigKeys.CatalogBrand);
                var entry = models.ById(
                    brand is null ? null : Draft(CatalogDeviceKey(brand))
                );

                if (entry is null || entry.BrandId != brand)
                {
                    return ConfigFlowResult.Error(
                        BuildOtherStep(editing),
                        Strings.ConfigFlow.Device.FixFields(),
                        new Dictionary<string, LocalizedText>
                        {
                            [DeviceConfigKeys.CatalogDevice] =
                                Strings.ConfigFlow.Device.Other.Model.Invalid(),
                        }
                    );
                }

                _draft[DeviceConfigKeys.CatalogDevice] = entry.Id;

                return Complete(name, DeviceType.Catalog);
            }

            case StepDetails:
            {
                var errors = ValidateDetails(type);
                if (errors.Count > 0)
                {
                    return ConfigFlowResult.Error(
                        await BuildDetailsStepAsync(name, type, editing, cancellationToken),
                        Strings.ConfigFlow.Device.FixFields(),
                        errors
                    );
                }

                return type == DeviceType.KdeConnect
                    ? await BeginPairingAsync(name, editing, cancellationToken)
                    : Complete(name, type);
            }

            case StepPair:
                return await ContinuePairingAsync(name, editing, cancellationToken);

            default:
                return ConfigFlowResult.Error(
                    BuildBasicsStep(editing),
                    Strings.ConfigFlow.Device.UnknownStep()
                );
        }
    }

    private Dictionary<string, LocalizedText> ValidateDetails(DeviceType type)
    {
        var errors = new Dictionary<string, LocalizedText>();

        switch (type)
        {
            case DeviceType.AdbPhone when ResolvedAdbAddress() is not { Length: > 0 }:
                errors[DeviceConfigKeys.AdbAddress] = MacroDeckStrings.Validation.Required(
                    Strings.ConfigFlow.Device.AdbAddress.Label()
                );
                break;

            case DeviceType.Bluetooth when ResolvedBluetoothName() is not { Length: > 0 }:
                errors[DeviceConfigKeys.BluetoothName] = MacroDeckStrings.Validation.Required(
                    Strings.ConfigFlow.Device.BluetoothName.Label()
                );
                break;

            case DeviceType.KdeConnect
                when Draft(DeviceConfigKeys.KdeConnectHost) is null
                    && Draft(DeviceConfigKeys.KdeConnectDevice) is null:
                errors[DeviceConfigKeys.KdeConnectHost] = MacroDeckStrings.Validation.Required(
                    Strings.ConfigFlow.Device.KdeConnectHost.Label()
                );
                break;
        }

        return errors;
    }

    private ConfigFlowResult Complete(string name, DeviceType type)
    {
        var values = new Dictionary<string, ConfigFlowValue>(StringComparer.Ordinal)
        {
            [DeviceConfigKeys.Name] = ConfigFlowValue.Plain(name),
            [DeviceConfigKeys.Type] = ConfigFlowValue.Plain(DeviceConfigKeys.TypeValue(type)),
        };

        switch (type)
        {
            case DeviceType.Catalog:
                values[DeviceConfigKeys.CatalogDevice] = ConfigFlowValue.Plain(
                    Draft(DeviceConfigKeys.CatalogDevice)
                );
                break;

            case DeviceType.AdbPhone:
                values[DeviceConfigKeys.AdbAddress] = ConfigFlowValue.Plain(
                    ResolvedAdbAddress()
                );
                values[DeviceConfigKeys.Kind] = ConfigFlowValue.Plain(ResolvedKind(type));
                break;

            case DeviceType.Bluetooth:
                values[DeviceConfigKeys.BluetoothName] = ConfigFlowValue.Plain(
                    ResolvedBluetoothName()
                );
                values[DeviceConfigKeys.Kind] = ConfigFlowValue.Plain(ResolvedKind(type));
                break;

            case DeviceType.KdeConnect when _paired is { } paired:
                values[DeviceConfigKeys.KdeConnectDevice] = ConfigFlowValue.Plain(paired.DeviceId);
                values[DeviceConfigKeys.KdeConnectHost] = ConfigFlowValue.Plain(paired.Host ?? "");
                values[DeviceConfigKeys.KdeConnectIdentity] = ConfigFlowValue.Secret(paired.Identity);
                values[DeviceConfigKeys.KdeConnectPeerCertificate] = ConfigFlowValue.Plain(
                    paired.PeerCertificate
                );
                values[DeviceConfigKeys.Kind] = ConfigFlowValue.Plain(ResolvedKind(type));
                break;
        }

        logger.Information(
            "Device config complete: {Name} ({Type}).",
            name,
            DeviceConfigKeys.TypeValue(type)
        );
        return ConfigFlowResult.Complete(name, values);
    }

    private ConfigFlowStep BuildBasicsStep(BatterySlot? editing)
    {
        var editingCategory = editing is null
            ? null
            : DeviceConfigKeys.TypeToCategory(editing.Type);

        var categoryOptions = new[]
        {
            new ActionParameterOption
            {
                Value = DeviceConfigKeys.TypeAdbPhone,
                Label = Strings.ConfigFlow.Device.Category.AdbPhone(),
            },
            new ActionParameterOption
            {
                Value = DeviceConfigKeys.TypeBluetooth,
                Label = Strings.ConfigFlow.Device.Category.Bluetooth(),
            },
            new ActionParameterOption
            {
                Value = DeviceConfigKeys.TypeKdeConnect,
                Label = Strings.ConfigFlow.Device.Category.KdeConnect(),
            },
            new ActionParameterOption
            {
                Value = DeviceConfigKeys.TypeSystem,
                Label = Strings.ConfigFlow.Device.Category.System(),
            },
            new ActionParameterOption
            {
                Value = DeviceConfigKeys.CategoryOther,
                Label = Strings.ConfigFlow.Device.Category.Other(),
            },
        };

        return new ConfigFlowStep
        {
            StepId = StepBasics,
            Title = editing is null
                ? Strings.ConfigFlow.Device.Title()
                : Strings.ConfigFlow.Device.EditTitle(editing.DisplayName),
            Description = Strings.ConfigFlow.Device.Description(),
            Fields =
            [
                ActionParameter.Text(
                    DeviceConfigKeys.Name,
                    label: Strings.ConfigFlow.Device.Name.Label(),
                    defaultValue: Draft(DeviceConfigKeys.Name) ?? editing?.DisplayName,
                    required: true
                ),
                ActionParameter.Choice(
                    DeviceConfigKeys.Category,
                    categoryOptions,
                    label: Strings.ConfigFlow.Device.Category.Label(),
                    defaultValue: Draft(DeviceConfigKeys.Category)
                        ?? editingCategory
                        ?? DeviceConfigKeys.TypeAdbPhone,
                    required: true
                ),
            ],
        };
    }

    private ConfigFlowStep BuildOtherStep(BatterySlot? editing)
    {
        var editingEntry = editing is null ? null : models.For(editing);
        var brands = models.Brands;
        var selectedBrand =
            Draft(DeviceConfigKeys.CatalogBrand) ?? editingEntry?.BrandId ?? brands[0].Id;

        var fields = new List<ActionParameter>
        {
            ActionParameter.Choice(
                DeviceConfigKeys.CatalogBrand,
                brands
                    .Select(b => new ActionParameterOption { Value = b.Id, Label = b.Label })
                    .ToArray(),
                label: Strings.ConfigFlow.Device.Other.Brand.Label(),
                defaultValue: selectedBrand,
                required: true
            ),
        };

        foreach (var (brandId, _) in brands)
        {
            var brandModels = models.ModelsFor(brandId);
            var defaultModel =
                Draft(CatalogDeviceKey(brandId))
                ?? (editingEntry?.BrandId == brandId ? editingEntry.Id : null)
                ?? brandModels[0].Id;

            fields.Add(
                ActionParameter
                    .Choice(
                        CatalogDeviceKey(brandId),
                        brandModels
                            .Select(m => new ActionParameterOption
                            {
                                Value = m.Id,
                                Label = m.Name,
                            })
                            .ToArray(),
                        label: Strings.ConfigFlow.Device.Other.Model.Label(),
                        defaultValue: defaultModel,
                        required: true
                    )
                    .OnlyWhen(DeviceConfigKeys.CatalogBrand, brandId)
            );
        }

        return new ConfigFlowStep
        {
            StepId = StepOther,
            Title = Strings.ConfigFlow.Device.Other.Title(),
            Description = Strings.ConfigFlow.Device.Other.Description(),
            Fields = fields,
            Links =
            [
                new ConfigFlowLink
                {
                    Label = Strings.ConfigFlow.Device.Other.AddMissingLink(),
                    Url = AddingADeviceDocUrl,
                },
            ],
        };
    }

    private async Task<ConfigFlowStep> BuildDetailsStepAsync(
        string name,
        DeviceType type,
        BatterySlot? editing,
        CancellationToken cancellationToken
    )
    {
        var fields = new List<ActionParameter>();
        var advanced = new List<ActionParameter>();

        switch (type)
        {
            case DeviceType.AdbPhone:
            {
                var phones = await DiscoverAsync(
                    discovery.ListAndroidDevicesAsync,
                    "Android",
                    cancellationToken
                );
                var options = phones.Select(AdbAddressOption).ToArray();
                fields.Add(
                    PickerField(
                        DeviceConfigKeys.AdbAddress,
                        options,
                        Strings.ConfigFlow.Device.AdbAddress.Label(),
                        Strings.ConfigFlow.Device.AdbAddress.Description(),
                        Strings.ConfigFlow.Device.AdbAddress.ListDescription(),
                        placeholder: "192.168.1.42:5555"
                    )
                );
                if (options.Length > 0 && Draft(DeviceConfigKeys.AdbAddress) is not { Length: > 0 })
                {
                    advanced.Add(
                        CustomField(
                            DeviceConfigKeys.AdbAddressCustom,
                            Strings.ConfigFlow.Device.AdbAddressCustom.Label(),
                            Strings.ConfigFlow.Device.AdbAddressCustom.Description()
                        )
                    );
                }

                fields.Add(KindField(type));
                break;
            }

            case DeviceType.Bluetooth:
            {
                var bluetoothDevices = await DiscoverAsync(
                    discovery.ListBluetoothDevicesAsync,
                    "Bluetooth",
                    cancellationToken
                );
                var options = bluetoothDevices.Select(BluetoothNameOption).ToArray();
                fields.Add(
                    PickerField(
                        DeviceConfigKeys.BluetoothName,
                        options,
                        Strings.ConfigFlow.Device.BluetoothName.Label(),
                        Strings.ConfigFlow.Device.BluetoothName.Description(),
                        Strings.ConfigFlow.Device.BluetoothName.ListDescription()
                    )
                );
                if (
                    options.Length > 0
                    && Draft(DeviceConfigKeys.BluetoothName) is not { Length: > 0 }
                )
                {
                    advanced.Add(
                        CustomField(
                            DeviceConfigKeys.BluetoothNameCustom,
                            Strings.ConfigFlow.Device.BluetoothNameCustom.Label(),
                            Strings.ConfigFlow.Device.BluetoothNameCustom.Description()
                        )
                    );
                }

                fields.Add(KindField(type));
                break;
            }

            case DeviceType.KdeConnect:
            {
                _kdeConnectDevices = await DiscoverAsync(
                    discovery.ListKdeConnectDevicesAsync,
                    "KDE Connect",
                    cancellationToken
                );
                var options = KdeConnectOptions(editing);
                if (options.Length > 0)
                {
                    var selected = Draft(DeviceConfigKeys.KdeConnectDevice);
                    fields.Add(
                        ActionParameter.Choice(
                            DeviceConfigKeys.KdeConnectDevice,
                            options,
                            label: Strings.ConfigFlow.Device.KdeConnectDevice.Label(),
                            description: Strings.ConfigFlow.Device.KdeConnectDevice.ListDescription(),
                            defaultValue: options.Any(o => o.Value == selected)
                                ? selected
                                : options[0].Value,
                            required: true
                        )
                    );
                    advanced.Add(
                        CustomField(
                            DeviceConfigKeys.KdeConnectHost,
                            Strings.ConfigFlow.Device.KdeConnectHostCustom.Label(),
                            Strings.ConfigFlow.Device.KdeConnectHostCustom.Description()
                        )
                    );
                }
                else
                {
                    fields.Add(
                        ActionParameter.Text(
                            DeviceConfigKeys.KdeConnectHost,
                            label: Strings.ConfigFlow.Device.KdeConnectHost.Label(),
                            description: Strings.ConfigFlow.Device.KdeConnectHost.Description(),
                            placeholder: "192.168.1.42",
                            defaultValue: Draft(DeviceConfigKeys.KdeConnectHost)
                        )
                    );
                }

                fields.Add(KindField(type));
                break;
            }
        }

        return new ConfigFlowStep
        {
            StepId = StepDetails,
            Title = Strings.ConfigFlow.Device.DetailsTitle(
                name.Length > 0 ? name : editing?.DisplayName ?? string.Empty
            ),
            Description = Strings.ConfigFlow.Device.DetailsDescription(),
            Fields = fields,
            AdvancedFields = advanced,
        };
    }

    private static ActionParameterOption BluetoothNameOption(BluetoothDeviceCandidate device) =>
        new()
        {
            Value = device.Name,
            Label = device.Percent is { } percent
                ? Strings.ConfigFlow.Device.BluetoothName.OptionWithBattery(
                    device.Name,
                    $"{percent}%"
                )
                : Strings.ConfigFlow.Device.BluetoothName.OptionWithoutBattery(device.Name),
        };

    private static ActionParameterOption AdbAddressOption(AndroidDeviceCandidate phone) =>
        new()
        {
            Value = phone.Serial,
            Label = phone switch
            {
                { NeedsAuthorization: true } =>
                    Strings.ConfigFlow.Device.AdbAddress.OptionUnauthorized(
                        phone.Model,
                        phone.Serial
                    ),
                { Percent: { } percent } => Strings.ConfigFlow.Device.AdbAddress.OptionWithBattery(
                    phone.Model,
                    phone.Serial,
                    $"{percent}%"
                ),
                _ => Strings.ConfigFlow.Device.AdbAddress.OptionWithoutBattery(
                    phone.Model,
                    phone.Serial
                ),
            },
        };

    private ActionParameter KindField(DeviceType type) =>
        ActionParameter.Choice(
            DeviceConfigKeys.Kind,
            KindOptions
                .Select(o => new ActionParameterOption
                {
                    Value = DeviceConfigKeys.KindValue(o.Kind),
                    Label = o.Label,
                })
                .ToArray(),
            label: Strings.ConfigFlow.Device.Kind.Label(),
            defaultValue: ResolvedKind(type)
        );

    private string ResolvedKind(DeviceType type)
    {
        if (Draft(DeviceConfigKeys.Kind) is { } chosen && chosen != _guessedKind)
        {
            return chosen;
        }

        _guessedKind = DeviceConfigKeys.KindValue(
            type switch
            {
                DeviceType.Bluetooth => BatterySourceKind.Headset,
                DeviceType.KdeConnect => KdeConnectKind(_pairedType ?? SelectedKdeConnectDevice()?.Type),
                _ => BatterySourceKind.Phone,
            }
        );
        return _guessedKind;
    }

    private KdeConnectDeviceCandidate? SelectedKdeConnectDevice() =>
        _kdeConnectDevices.FirstOrDefault(d => d.DeviceId == Draft(DeviceConfigKeys.KdeConnectDevice))
        ?? (_kdeConnectDevices.Count > 0 ? _kdeConnectDevices[0] : null);

    private static BatterySourceKind KdeConnectKind(string? deviceType) =>
        deviceType switch
        {
            "tablet" => BatterySourceKind.Tablet,
            "desktop" or "laptop" or "tv" => BatterySourceKind.Other,
            _ => BatterySourceKind.Phone,
        };

    private ActionParameterOption[] KdeConnectOptions(BatterySlot? editing)
    {
        var options = _kdeConnectDevices
            .Select(d => new ActionParameterOption
            {
                Value = d.DeviceId,
                Label = Strings.ConfigFlow.Device.KdeConnectDevice.Option(d.Name),
            })
            .ToList();
        if (
            editing?.KdeConnect is { Host: null } saved
            && options.All(o => o.Value != saved.DeviceId)
        )
        {
            options.Insert(
                0,
                new ActionParameterOption
                {
                    Value = saved.DeviceId,
                    Label = Strings.ConfigFlow.Device.KdeConnectDevice.OptionNotFound(
                        editing.DisplayName
                    ),
                }
            );
        }

        return [.. options];
    }

    private async Task<ConfigFlowResult> BeginPairingAsync(
        string name,
        BatterySlot? editing,
        CancellationToken cancellationToken
    )
    {
        var host = Draft(DeviceConfigKeys.KdeConnectHost)?.Trim();
        var deviceId = host is null ? Draft(DeviceConfigKeys.KdeConnectDevice) : null;

        if (
            editing?.KdeConnect is { } saved
            && (host is null ? saved.Host is null && saved.DeviceId == deviceId : saved.Host == host)
        )
        {
            _paired = saved;
            return Complete(name, DeviceType.KdeConnect);
        }

        IReadOnlyList<string> addresses = host is not null
            ? [host]
            : _kdeConnectDevices.FirstOrDefault(d => d.DeviceId == deviceId)?.Addresses ?? [];

        await EndPairingAsync();
        try
        {
            _pairing = await kdeConnect.BeginAsync(addresses, deviceId, cancellationToken);
        }
        catch (KdeConnectException exception)
        {
            logger.Warning("KDE Connect pairing could not start: {Error}", exception.Message);
            return ConfigFlowResult.Error(
                await BuildDetailsStepAsync(name, DeviceType.KdeConnect, editing, cancellationToken),
                Strings.ConfigFlow.Device.KdeConnectPair.ConnectFailed()
            );
        }

        return ConfigFlowResult.Step(BuildPairStep(_pairing));
    }

    private async Task<ConfigFlowResult> ContinuePairingAsync(
        string name,
        BatterySlot? editing,
        CancellationToken cancellationToken
    )
    {
        if (_pairing is not { } pairing)
        {
            return ConfigFlowResult.Step(
                await BuildDetailsStepAsync(name, DeviceType.KdeConnect, editing, cancellationToken)
            );
        }

        switch (pairing.State)
        {
            case KdeConnectPairingState.Accepted:
                _paired = pairing.ToPairing(Draft(DeviceConfigKeys.KdeConnectHost)?.Trim());
                _pairedType = pairing.Peer.Type;
                await EndPairingAsync();
                return Complete(name, DeviceType.KdeConnect);

            case KdeConnectPairingState.Waiting when pairing.RequestExpired:
                try
                {
                    await pairing.RequestAgainAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (pairing.State != KdeConnectPairingState.Waiting)
                    {
                        return await ContinuePairingAsync(name, editing, cancellationToken);
                    }

                    return await PairingFailedAsync(
                        name,
                        editing,
                        Strings.ConfigFlow.Device.KdeConnectPair.Lost(),
                        cancellationToken
                    );
                }

                return ConfigFlowResult.Error(
                    BuildPairStep(pairing),
                    Strings.ConfigFlow.Device.KdeConnectPair.Expired()
                );

            case KdeConnectPairingState.Waiting:
                return ConfigFlowResult.Error(
                    BuildPairStep(pairing),
                    Strings.ConfigFlow.Device.KdeConnectPair.Waiting(pairing.Peer.Name)
                );

            case KdeConnectPairingState.Rejected:
                return await PairingFailedAsync(
                    name,
                    editing,
                    Strings.ConfigFlow.Device.KdeConnectPair.Rejected(),
                    cancellationToken
                );

            default:
                return await PairingFailedAsync(
                    name,
                    editing,
                    Strings.ConfigFlow.Device.KdeConnectPair.Lost(),
                    cancellationToken
                );
        }
    }

    private async Task<ConfigFlowResult> PairingFailedAsync(
        string name,
        BatterySlot? editing,
        LocalizedText message,
        CancellationToken cancellationToken
    )
    {
        await EndPairingAsync();
        return ConfigFlowResult.Error(
            await BuildDetailsStepAsync(name, DeviceType.KdeConnect, editing, cancellationToken),
            message
        );
    }

    private static ConfigFlowStep BuildPairStep(IKdeConnectPairingSession pairing) =>
        new()
        {
            StepId = StepPair,
            Fields = [],
            Title = Strings.ConfigFlow.Device.KdeConnectPair.Title(pairing.Peer.Name),
            Description = Strings.ConfigFlow.Device.KdeConnectPair.Description(
                computer: KdeConnectProtocol.DeviceName,
                name: pairing.Peer.Name
            ),
            Values =
            [
                new ConfigFlowCopyValue
                {
                    Label = Strings.ConfigFlow.Device.KdeConnectPair.Code(),
                    Value = pairing.VerificationKey,
                },
            ],
        };

    private async Task EndPairingAsync()
    {
        if (_pairing is { } pairing)
        {
            _pairing = null;
            await pairing.DisposeAsync();
        }
    }

    private string? ResolvedBluetoothName() =>
        Draft(DeviceConfigKeys.BluetoothNameCustom) ?? Draft(DeviceConfigKeys.BluetoothName);

    private string? ResolvedAdbAddress() =>
        (Draft(DeviceConfigKeys.AdbAddressCustom) ?? Draft(DeviceConfigKeys.AdbAddress))?.Trim();

    // A list of what is connected now, or a text field when nothing was found or an existing
    // value is being edited (it may belong to a device that is not connected right now).
    private ActionParameter PickerField(
        string key,
        ActionParameterOption[] options,
        LocalizedText label,
        LocalizedText textDescription,
        LocalizedText listDescription,
        string? placeholder = null
    )
    {
        var current = Draft(key);

        if (current is { Length: > 0 } || options.Length == 0)
        {
            return ActionParameter.Text(
                key,
                label: label,
                description: textDescription,
                placeholder: placeholder,
                defaultValue: current
            );
        }

        return ActionParameter.Choice(
            key,
            options,
            label: label,
            description: listDescription,
            defaultValue: options[0].Value,
            required: true
        );
    }

    private ActionParameter CustomField(
        string key,
        LocalizedText label,
        LocalizedText description
    ) => ActionParameter.Text(key, label: label, description: description, defaultValue: Draft(key));

    private void SeedDraftFrom(BatterySlot slot)
    {
        _draft[DeviceConfigKeys.Name] = slot.DisplayName;
        _draft[DeviceConfigKeys.Category] = DeviceConfigKeys.TypeToCategory(slot.Type);
        _draft[DeviceConfigKeys.AdbAddress] = slot.AdbAddress;
        _draft[DeviceConfigKeys.BluetoothName] = slot.BluetoothFriendlyName;
        _draft[DeviceConfigKeys.KdeConnectDevice] = slot.KdeConnect?.DeviceId;
        _draft[DeviceConfigKeys.KdeConnectHost] = slot.KdeConnect?.Host;
        if (slot.Type is DeviceType.Bluetooth or DeviceType.AdbPhone or DeviceType.KdeConnect)
        {
            _draft[DeviceConfigKeys.Kind] = DeviceConfigKeys.KindValue(slot.Kind);
        }

        if (models.For(slot) is { } catalogEntry)
        {
            _draft[DeviceConfigKeys.CatalogBrand] = catalogEntry.BrandId;
            _draft[CatalogDeviceKey(catalogEntry.BrandId)] = catalogEntry.Id;
        }
    }

    private static string CatalogDeviceKey(string brandId) =>
        $"{DeviceConfigKeys.CatalogDevice}:{brandId}";

    private BatterySlot? FindEditing(IConfigFlowContext context)
    {
        var title = (context as IConfigFlowEntryContext)?.EntryTitle;
        return string.IsNullOrEmpty(title)
            ? null
            : currentDevices.FirstOrDefault(d =>
                string.Equals(d.DisplayName, title, StringComparison.Ordinal)
            );
    }

    private void Merge(IReadOnlyDictionary<string, object?> input)
    {
        foreach (var (key, value) in input)
        {
            if (value is string s)
            {
                _draft[key] = s.Length == 0 ? null : s;
            }
            else if (value is null && _draft.ContainsKey(key))
            {
                _draft[key] = null;
            }
        }
    }

    private string? Draft(string key) =>
        _draft.GetValueOrDefault(key) is { Length: > 0 } s ? s : null;

    private DeviceType ResolveType() =>
        Draft(DeviceConfigKeys.Category) == DeviceConfigKeys.CategoryOther
            ? DeviceType.Catalog
            : DeviceConfigKeys.CategoryToType(Draft(DeviceConfigKeys.Category))
                ?? DeviceType.AdbPhone;

    private async Task<IReadOnlyList<T>> DiscoverAsync<T>(
        Func<CancellationToken, Task<IReadOnlyList<T>>> list,
        string what,
        CancellationToken cancellationToken
    )
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(DiscoveryBudget);

        var work = Guard(() => list(cts.Token), Array.Empty<T>());
        var deadline = Task.Delay(
            DiscoveryBudget + TimeSpan.FromMilliseconds(500),
            CancellationToken.None
        );
        if (await Task.WhenAny(work, deadline).ConfigureAwait(false) != work)
        {
            logger.Warning(
                "{What} discovery did not finish within {Budget}s; serving a text field.",
                what,
                DiscoveryBudget.TotalSeconds
            );
            return [];
        }

        return await work.ConfigureAwait(false);
    }

    private static async Task<T> Guard<T>(Func<Task<T>> load, T fallback)
    {
        try
        {
            return await load().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return fallback;
        }
    }
}
