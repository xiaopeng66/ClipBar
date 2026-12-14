using System.Text.Json;
using System.Threading;
using ClipBar.Core.Models;

namespace ClipBar.Core.Settings;

public enum SettingsLoadWarningKind
{
    Unreadable,
    Corrupt,
    LegacyPanelPinMigrated,
}

public sealed record SettingsLoadWarning(
    SettingsLoadWarningKind Kind,
    string? BackupPath = null,
    string? Details = null);

public enum SettingsFileState
{
    Missing,
    Loaded,
    Corrupt,
    Unreadable,
}

public sealed record SettingsLoadSnapshot(
    AppSettings Settings,
    SettingsFileState FileState,
    JsonElement? RawMaxItems,
    int MaxItemsFieldCount,
    SettingsLoadWarning? Warning)
{
    public JsonElement? RawVersion { get; init; }
    public int VersionFieldCount { get; init; }
    public JsonElement? RawUnlimitedHistory { get; init; }
    public int UnlimitedHistoryFieldCount { get; init; }
}

/// <summary>A mirror input from a read-only authority adapter, not a JSON-derived policy.</summary>
public sealed record RetentionMirrorPolicyV1(
    string StoreIdentity, long PolicyVersion, bool Unlimited, long LastFiniteLimit);

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _path;
    private readonly Action? _beforeQuarantine;
    private readonly Action? _onPathLockContention;

    public JsonSettingsStore(string path) : this(path, null) { }

    internal JsonSettingsStore(
        string path,
        Action? beforeQuarantine,
        Action? onPathLockContention = null)
    {
        _path = Path.GetFullPath(path);
        _beforeQuarantine = beforeQuarantine;
        _onPathLockContention = onPathLockContention;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    /// <summary>
    /// Describes a fallback or in-memory migration during the last <see cref="Load"/>. The UI
    /// owns localized wording; a successful read with no migration leaves this null.
    /// </summary>
    public SettingsLoadWarning? LastLoadWarning { get; private set; }

    public AppSettings Load() => LoadWithMetadata().Settings;

    public SettingsLoadSnapshot LoadWithMetadata()
    {
        LastLoadWarning = null;
        FileStream pathLock;
        try
        {
            pathLock = AcquirePathLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastLoadWarning = new SettingsLoadWarning(SettingsLoadWarningKind.Unreadable, Details: ex.Message);
            return new(new AppSettings(), SettingsFileState.Unreadable, null, 0, LastLoadWarning);
        }

        using var pathLockScope = pathLock;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (!File.Exists(_path))
                return new(new AppSettings(), SettingsFileState.Missing, null, 0, LastLoadWarning);

            byte[] failedVersion;
            try
            {
                failedVersion = File.ReadAllBytes(_path);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastLoadWarning = new SettingsLoadWarning(SettingsLoadWarningKind.Unreadable, Details: ex.Message);
                return new(new AppSettings(), SettingsFileState.Unreadable, null, 0, LastLoadWarning);
            }

            JsonElement? rawMaxItems = null;
            var maxItemsFieldCount = 0;
            JsonElement? rawVersion = null;
            var versionFieldCount = 0;
            JsonElement? rawUnlimitedHistory = null;
            var unlimitedHistoryFieldCount = 0;
            try
            {
                using var stream = new MemoryStream(failedVersion, writable: false);
                using var text = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                using var document = JsonDocument.Parse(text.ReadToEnd());
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException("The settings file must contain an object.");
                // Provenance comes from the same bytes as Settings, before typed deserialization.
                // Keep duplicates visible and detach the token from this document's lifetime.
                // Neither the last token nor fallback settings establish a confirmed quota.
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Name.Equals(nameof(AppSettings.MaxItems), StringComparison.OrdinalIgnoreCase))
                    {
                        rawMaxItems = property.Value.Clone();
                        maxItemsFieldCount++;
                    }
                    else if (property.Name.Equals(nameof(AppSettings.Version), StringComparison.OrdinalIgnoreCase))
                    {
                        rawVersion = property.Value.Clone();
                        versionFieldCount++;
                    }
                    else if (property.Name.Equals("UnlimitedHistory", StringComparison.OrdinalIgnoreCase))
                    {
                        rawUnlimitedHistory = property.Value.Clone();
                        unlimitedHistoryFieldCount++;
                    }
                }

                var settings = ReadSettings(document.RootElement);
                return new(settings, SettingsFileState.Loaded, rawMaxItems, maxItemsFieldCount, LastLoadWarning)
                {
                    RawVersion = rawVersion,
                    VersionFieldCount = versionFieldCount,
                    RawUnlimitedHistory = rawUnlimitedHistory,
                    UnlimitedHistoryFieldCount = unlimitedHistoryFieldCount,
                };
            }
            catch (JsonException ex)
            {
                _beforeQuarantine?.Invoke();
                var result = Quarantine(failedVersion, out var backup);
                if (result == QuarantineResult.Changed)
                {
                    LastLoadWarning = null;
                    continue;
                }

                var fileState = result == QuarantineResult.Moved ? SettingsFileState.Corrupt : SettingsFileState.Unreadable;
                LastLoadWarning = new SettingsLoadWarning(
                    result == QuarantineResult.Moved ? SettingsLoadWarningKind.Corrupt : SettingsLoadWarningKind.Unreadable,
                    backup,
                    ex.Message);
                return new(new AppSettings(), fileState, rawMaxItems, maxItemsFieldCount, LastLoadWarning)
                {
                    RawVersion = rawVersion,
                    VersionFieldCount = versionFieldCount,
                    RawUnlimitedHistory = rawUnlimitedHistory,
                    UnlimitedHistoryFieldCount = unlimitedHistoryFieldCount,
                };
            }
        }

        LastLoadWarning = new SettingsLoadWarning(
            SettingsLoadWarningKind.Unreadable,
            Details: "The settings file kept changing while it was being read.");
        return new(new AppSettings(), SettingsFileState.Unreadable, null, 0, LastLoadWarning);
    }

    /// <summary>
    /// Reads one captured file version into raw provenance, loader metadata, and an optional typed
    /// JSON mirror. The mirror and the legacy settings projection are never authority results.
    /// This entry does not quarantine, save, or change the legacy loader's LastLoadWarning.
    /// </summary>
    public RetentionSettingsLoadSnapshotV1 LoadRetentionSettingsV1(string expectedStoreIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedStoreIdentity);

        JsonElement? rawVersion = null;
        var versionFieldCount = 0;
        JsonElement? rawMaxItems = null;
        var maxItemsFieldCount = 0;
        JsonElement? rawUnlimitedHistory = null;
        var unlimitedHistoryFieldCount = 0;
        JsonElement? rawPolicyVersion = null;
        var policyVersionFieldCount = 0;
        JsonElement? rawStoreIdentity = null;
        var storeIdentityFieldCount = 0;
        var settings = new AppSettings();
        var fileState = SettingsFileState.Loaded;
        SettingsLoadWarning? warning = null;

        try
        {
            using var pathLock = AcquirePathLock();
            var bytes = File.ReadAllBytes(_path);
            using var stream = new MemoryStream(bytes, writable: false);
            using var text = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            using var document = JsonDocument.Parse(text.ReadToEnd());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("The settings file must contain an object.");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals(nameof(AppSettings.Version), StringComparison.OrdinalIgnoreCase))
                {
                    rawVersion = property.Value.Clone();
                    versionFieldCount++;
                }
                else if (property.Name.Equals(nameof(AppSettings.MaxItems), StringComparison.OrdinalIgnoreCase))
                {
                    rawMaxItems = property.Value.Clone();
                    maxItemsFieldCount++;
                }
                else if (property.Name.Equals("UnlimitedHistory", StringComparison.OrdinalIgnoreCase))
                {
                    rawUnlimitedHistory = property.Value.Clone();
                    unlimitedHistoryFieldCount++;
                }
                else if (property.Name.Equals("RetentionPolicyVersion", StringComparison.OrdinalIgnoreCase))
                {
                    rawPolicyVersion = property.Value.Clone();
                    policyVersionFieldCount++;
                }
                else if (property.Name.Equals("RetentionStoreIdentity", StringComparison.OrdinalIgnoreCase))
                {
                    rawStoreIdentity = property.Value.Clone();
                    storeIdentityFieldCount++;
                }
            }
            settings = ReadRetentionSettingsProjectionV1(document.RootElement, out warning);
        }
        catch (FileNotFoundException)
        {
            fileState = SettingsFileState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            fileState = SettingsFileState.Missing;
        }
        catch (JsonException ex)
        {
            fileState = SettingsFileState.Corrupt;
            warning = new SettingsLoadWarning(SettingsLoadWarningKind.Corrupt, Details: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fileState = SettingsFileState.Unreadable;
            warning = new SettingsLoadWarning(SettingsLoadWarningKind.Unreadable, Details: ex.Message);
        }

        var source = new SettingsLoadSnapshot(settings, fileState, rawMaxItems, maxItemsFieldCount, warning)
        {
            RawVersion = rawVersion,
            VersionFieldCount = versionFieldCount,
            RawUnlimitedHistory = rawUnlimitedHistory,
            UnlimitedHistoryFieldCount = unlimitedHistoryFieldCount,
        };
        RetentionJsonMirrorV1? parsedMirror = null;
        if (versionFieldCount == 1
            && rawVersion is { ValueKind: JsonValueKind.Number } version
            && version.TryGetInt32(out var formatVersion)
            && formatVersion == 3
            && maxItemsFieldCount == 1
            && rawMaxItems is { ValueKind: JsonValueKind.Number } maxItems
            && maxItems.TryGetInt64(out var lastFiniteLimit)
            && lastFiniteLimit >= 0
            && unlimitedHistoryFieldCount == 1
            && rawUnlimitedHistory is { ValueKind: JsonValueKind.True or JsonValueKind.False } unlimited
            && policyVersionFieldCount == 1
            && rawPolicyVersion is { ValueKind: JsonValueKind.Number } policyVersion
            && policyVersion.TryGetInt64(out var parsedPolicyVersion)
            && parsedPolicyVersion >= 0
            && storeIdentityFieldCount == 1
            && rawStoreIdentity is { ValueKind: JsonValueKind.String } storeIdentity
            && !string.IsNullOrWhiteSpace(storeIdentity.GetString())
            && string.Equals(storeIdentity.GetString(), expectedStoreIdentity, StringComparison.Ordinal))
        {
            parsedMirror = new(
                storeIdentity.GetString()!,
                parsedPolicyVersion,
                unlimited.GetBoolean(),
                lastFiniteLimit);
        }

        return new(
            source,
            rawVersion,
            versionFieldCount,
            rawMaxItems,
            maxItemsFieldCount,
            rawUnlimitedHistory,
            unlimitedHistoryFieldCount,
            rawPolicyVersion,
            policyVersionFieldCount,
            rawStoreIdentity,
            storeIdentityFieldCount,
            parsedMirror);
    }

    private static AppSettings ReadRetentionSettingsProjectionV1(JsonElement root, out SettingsLoadWarning? warning)
    {
        JsonElement language = default;
        JsonElement pin = default;
        JsonElement legacyPin = default;
        var hasPin = false;

        // Preserve the old language/pin migration and unrelated typed-field validation.
        // MaxItems is Int64 in AppSettings, so valid finite limits retain their exact value.
        using var canonical = new MemoryStream();
        using (var writer = new Utf8JsonWriter(canonical))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name.Equals(nameof(AppSettings.Language), StringComparison.OrdinalIgnoreCase))
                {
                    language = property.Value;
                }
                else if (property.Name.Equals(nameof(AppSettings.OpenPanelPinnedByDefault), StringComparison.OrdinalIgnoreCase))
                {
                    pin = property.Value;
                    hasPin = true;
                }
                else if (property.Name.Equals(nameof(AppSettings.KeepPanelOpenAfterPaste), StringComparison.OrdinalIgnoreCase))
                {
                    legacyPin = property.Value;
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteString(nameof(AppSettings.Language), AppSettings.CanonicalLanguage(
                language.ValueKind == JsonValueKind.String ? language.GetString() : null));
            writer.WriteBoolean(nameof(AppSettings.OpenPanelPinnedByDefault),
                (hasPin ? pin : legacyPin).ValueKind == JsonValueKind.True);
            writer.WriteEndObject();
        }

        var settings = JsonSerializer.Deserialize<AppSettings>(canonical.ToArray(), JsonOptions)!;
        warning = null;
        if (!hasPin && legacyPin.ValueKind is JsonValueKind.True or JsonValueKind.False)
            warning = new SettingsLoadWarning(SettingsLoadWarningKind.LegacyPanelPinMigrated);
        return settings;
    }

    private AppSettings ReadSettings(JsonElement root)
    {
        JsonElement language = default;
        JsonElement pin = default;
        JsonElement legacyPin = default;
        var hasPin = false;

        // Presence, not truthiness, decides migration. Even a malformed new value must not
        // resurrect a legacy true. Only these optional fields are tolerant; unrelated invalid
        // settings retain the existing quarantine behaviour.
        using var canonical = new MemoryStream();
        using (var writer = new Utf8JsonWriter(canonical))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name.Equals(nameof(AppSettings.Language), StringComparison.OrdinalIgnoreCase))
                {
                    language = property.Value;
                }
                else if (property.Name.Equals(nameof(AppSettings.OpenPanelPinnedByDefault), StringComparison.OrdinalIgnoreCase))
                {
                    pin = property.Value;
                    hasPin = true;
                }
                else if (property.Name.Equals(nameof(AppSettings.KeepPanelOpenAfterPaste), StringComparison.OrdinalIgnoreCase))
                {
                    legacyPin = property.Value;
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteString(nameof(AppSettings.Language), AppSettings.CanonicalLanguage(
                language.ValueKind == JsonValueKind.String ? language.GetString() : null));
            writer.WriteBoolean(nameof(AppSettings.OpenPanelPinnedByDefault),
                (hasPin ? pin : legacyPin).ValueKind == JsonValueKind.True);
            writer.WriteEndObject();
        }

        var settings = JsonSerializer.Deserialize<AppSettings>(canonical.ToArray(), JsonOptions)!;
        if (!hasPin && legacyPin.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            LastLoadWarning = new SettingsLoadWarning(SettingsLoadWarningKind.LegacyPanelPinMigrated);
        }
        return settings;
    }

    private enum QuarantineResult
    {
        Moved,
        Changed,
        Failed,
    }

    private QuarantineResult Quarantine(byte[] expectedVersion, out string? backup)
    {
        backup = null;
        try
        {
            if (!File.Exists(_path)) return QuarantineResult.Changed;
            var currentVersion = File.ReadAllBytes(_path);
            if (!currentVersion.AsSpan().SequenceEqual(expectedVersion)) return QuarantineResult.Changed;

            backup = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N");
            File.Move(_path, backup);
            return QuarantineResult.Moved;
        }
        catch (FileNotFoundException)
        {
            return QuarantineResult.Changed;
        }
        catch (DirectoryNotFoundException)
        {
            return QuarantineResult.Changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return QuarantineResult.Failed;
        }
    }

    private FileStream AcquirePathLock()
    {
        var lockPath = _path + ".lock";
        var deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            try
            {
                // Keep the lock file in place: deleting it after release can let waiters lock a different file identity.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                _onPathLockContention?.Invoke();
                if (Environment.TickCount64 >= deadline)
                    throw new IOException("Timed out waiting for the settings-file lock.", ex);
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>
    /// Merges the draft's changed non-mirror fields into the latest JSON under the shared path
    /// gate, then writes the currently authoritative retention policy as a JSON mirror when one is active.
    /// The authority callback must be bounded and read-only: it must not hold a database write
    /// transaction or perform side effects. SQLite and JSON are not one atomic transaction.
    /// </summary>
    public void SaveMerged(AppSettings baseline, AppSettings draft, string expectedStoreIdentity,
        Func<RetentionMirrorPolicyV1?> readCurrentPolicy)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(readCurrentPolicy);
        if (string.IsNullOrWhiteSpace(expectedStoreIdentity))
            throw new ArgumentException("A settings-store identity is required.", nameof(expectedStoreIdentity));

        using var pathLock = AcquirePathLock();
        if (LastLoadWarning?.Kind == SettingsLoadWarningKind.Unreadable)
            throw new IOException("Settings cannot be merged until they have been successfully reloaded.");
        if (!File.Exists(_path))
            throw new IOException("The latest settings file is missing; an old snapshot cannot be replayed.");

        // Read and validate the actual latest bytes while holding the same cooperative gate used
        // by Save and Load. This method never quarantines malformed input or falls back to defaults.
        var latestBytes = File.ReadAllBytes(_path);
        using var latestStream = new MemoryStream(latestBytes, writable: false);
        using var latestText = new StreamReader(latestStream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var latestDocument = JsonDocument.Parse(latestText.ReadToEnd());
        var latestRoot = latestDocument.RootElement;
        var latestProperties = ReadUniqueProperties(latestRoot, "latest settings");
        using var baselineDocument = JsonDocument.Parse(JsonSerializer.Serialize(baseline, JsonOptions));
        using var draftDocument = JsonDocument.Parse(JsonSerializer.Serialize(draft, JsonOptions));
        var baselineProperties = ReadUniqueProperties(baselineDocument.RootElement, "baseline settings");
        var draftProperties = ReadUniqueProperties(draftDocument.RootElement, "draft settings");

        var changedFields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var candidateNames = new HashSet<string>(baselineProperties.Keys, StringComparer.OrdinalIgnoreCase);
        candidateNames.UnionWith(draftProperties.Keys);
        foreach (var name in candidateNames)
        {
            var hasBaseline = baselineProperties.TryGetValue(name, out var baselineValue);
            var hasDraft = draftProperties.TryGetValue(name, out var draftValue);
            if (hasBaseline != hasDraft)
                throw new InvalidDataException($"Settings field '{name}' cannot be added or removed by a merged save.");
            if (JsonValuesEqual(baselineValue, draftValue))
                continue;
            // The settings-file format version belongs to the latest file, never a stale UI draft.
            if (IsRetentionMirrorField(name) || name.Equals(nameof(AppSettings.Version), StringComparison.OrdinalIgnoreCase))
                continue;
            if (!latestProperties.TryGetValue(name, out var latestValue))
                throw new InvalidDataException($"Latest settings are missing the edited field '{name}'.");
            if (JsonValuesEqual(latestValue, draftValue))
                continue; // This edit has already been applied by another writer.
            if (!JsonValuesEqual(latestValue, baselineValue))
                throw new IOException($"Settings field '{name}' changed concurrently; the draft was not applied.");
            changedFields[name] = draftValue;
        }

        // The SQLite policy is authoritative. When retention is suspended, preserve any existing
        // mirror verbatim and merge only unrelated settings fields.
        var policy = readCurrentPolicy();
        var outputValues = new Dictionary<string, JsonElement>(changedFields, StringComparer.OrdinalIgnoreCase);
        if (policy is not null)
        {
            var hasMirrorIdentity = latestProperties.TryGetValue("RetentionStoreIdentity", out var mirrorIdentityValue);
            var hasMirrorVersion = latestProperties.TryGetValue("RetentionPolicyVersion", out var mirrorVersionValue);
            if (hasMirrorIdentity != hasMirrorVersion)
                throw new InvalidDataException("The latest retention mirror identity and version are incomplete.");
            long? existingPolicyVersion = null;
            bool? existingUnlimited = null;
            long? existingFiniteLimit = null;
            if (hasMirrorIdentity)
            {
                if (mirrorIdentityValue.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(mirrorIdentityValue.GetString())
                    || !string.Equals(mirrorIdentityValue.GetString(), expectedStoreIdentity, StringComparison.Ordinal))
                    throw new InvalidDataException("The latest retention mirror belongs to a different store.");
                existingPolicyVersion = mirrorVersionValue.ValueKind == JsonValueKind.Number
                    && mirrorVersionValue.TryGetInt64(out var parsedVersion)
                    ? parsedVersion
                    : throw new InvalidDataException("The latest retention mirror version is invalid.");
                existingUnlimited = GetRequiredBoolean(latestProperties, "UnlimitedHistory");
                existingFiniteLimit = GetRequiredInt64(latestProperties, "MaxItems");
                if (existingPolicyVersion.Value < 0 || existingFiniteLimit.Value < 0)
                    throw new InvalidDataException("The latest retention mirror contains an invalid value.");
            }

            if (string.IsNullOrWhiteSpace(policy.StoreIdentity)
                || !string.Equals(policy.StoreIdentity, expectedStoreIdentity, StringComparison.Ordinal))
                throw new InvalidDataException("The retention authority belongs to a different store.");
            if (policy.PolicyVersion < 0 || policy.LastFiniteLimit < 0)
                throw new InvalidDataException("The retention authority returned an invalid policy value.");
            if (existingPolicyVersion.HasValue && policy.PolicyVersion < existingPolicyVersion.Value)
                throw new IOException("The retention authority version regressed; the mirror was not changed.");
            if (existingPolicyVersion.HasValue && policy.PolicyVersion == existingPolicyVersion.Value
                && (policy.Unlimited != existingUnlimited!.Value
                    || policy.LastFiniteLimit != existingFiniteLimit!.Value))
                throw new IOException("The retention authority disagrees with the current mirror version.");

            // Retention fields always come from the authoritative read, never from the draft.
            outputValues["MaxItems"] = JsonSerializer.SerializeToElement(policy.LastFiniteLimit, JsonOptions);
            outputValues["UnlimitedHistory"] = JsonSerializer.SerializeToElement(policy.Unlimited, JsonOptions);
            outputValues["RetentionPolicyVersion"] = JsonSerializer.SerializeToElement(policy.PolicyVersion, JsonOptions);
            outputValues["RetentionStoreIdentity"] = JsonSerializer.SerializeToElement(policy.StoreIdentity, JsonOptions);
        }

        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var property in latestRoot.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (outputValues.TryGetValue(property.Name, out var value))
                    value.WriteTo(writer);
                else
                    property.Value.WriteTo(writer);
            }
            if (policy is not null)
            {
                foreach (var mirrorField in new[]
                {
                    "MaxItems", "UnlimitedHistory", "RetentionPolicyVersion", "RetentionStoreIdentity",
                })
                {
                    if (!latestProperties.ContainsKey(mirrorField))
                    {
                        writer.WritePropertyName(mirrorField);
                        outputValues[mirrorField].WriteTo(writer);
                    }
                }
            }
            writer.WriteEndObject();
        }

        var directory = Path.GetDirectoryName(_path)!;
        var temp = Path.Combine(directory, Path.GetRandomFileName() + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                output.Position = 0;
                output.CopyTo(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static Dictionary<string, JsonElement> ReadUniqueProperties(JsonElement root, string description)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"The {description} must be a JSON object.");
        var properties = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
                throw new InvalidDataException($"The {description} contains a case-insensitive duplicate field '{property.Name}'.");
        }
        return properties;
    }

    private static bool JsonValuesEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
            return false;
        return left.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => left.TryGetDecimal(out var leftNumber)
                && right.TryGetDecimal(out var rightNumber)
                ? leftNumber == rightNumber
                : string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
            JsonValueKind.Array => JsonArraysEqual(left, right),
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static bool JsonArraysEqual(JsonElement left, JsonElement right)
    {
        var leftItems = left.EnumerateArray();
        var rightItems = right.EnumerateArray();
        while (leftItems.MoveNext())
        {
            if (!rightItems.MoveNext() || !JsonValuesEqual(leftItems.Current, rightItems.Current))
                return false;
        }
        return !rightItems.MoveNext();
    }

    private static bool IsRetentionMirrorField(string name)
        => name.Equals("MaxItems", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UnlimitedHistory", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RetentionPolicyVersion", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RetentionStoreIdentity", StringComparison.OrdinalIgnoreCase);

    private static JsonElement GetRequiredProperty(
        IReadOnlyDictionary<string, JsonElement> properties, string name)
        => properties.TryGetValue(name, out var value)
            ? value
            : throw new InvalidDataException($"The settings file is missing required mirror field '{name}'.");

    private static long GetRequiredInt64(
        IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        var value = GetRequiredProperty(properties, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var result))
            throw new InvalidDataException($"The settings mirror field '{name}' is not an Int64 value.");
        return result;
    }

    private static bool GetRequiredBoolean(
        IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        var value = GetRequiredProperty(properties, name);
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"The settings mirror field '{name}' is not a Boolean value.");
        return value.GetBoolean();
    }

    public void Save(AppSettings settings)
    {
        using var pathLock = AcquirePathLock();
        if (LastLoadWarning?.Kind == SettingsLoadWarningKind.Unreadable)
        {
            throw new IOException("Settings cannot be saved until they have been successfully reloaded.");
        }

        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);

        // A fixed ".tmp" name collides when two instances write at once, and a plain
        // File.WriteAllText leaves the rename visible before the bytes reach the disk, so a
        // power cut could leave an empty settings file. Use a unique temp name and flush it
        // through the OS cache before swapping.
        var temp = Path.Combine(directory, Path.GetRandomFileName() + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream);
                var persisted = settings.Clone();
                persisted.Language = AppSettings.CanonicalLanguage(persisted.Language);
                writer.Write(JsonSerializer.Serialize(persisted, JsonOptions));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
