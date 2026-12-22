using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

// For Route66 packages reading their settings and routes from configuration, so every package reports a missing or
// misspelt setting the same way: by its full path, such as Route66:AzureServiceBus:Send:0:Queue.
public static class Route66ConfigurationExtensions
{
    internal static T? ReadSettings<T>(this IConfiguration section, string name, params string[] keys) where T : class, new()
    {
        var settings = section.GetChildren().FirstOrDefault(child => string.Equals(child.Key, name, StringComparison.OrdinalIgnoreCase));
        if (settings is null) return null;
        if (settings.Value is not null || !settings.GetChildren().Any())
            throw new InvalidOperationException($"{settings.Path} must contain named settings.");
        settings.EnsureOnlyKnownSettings(keys);
        foreach (var child in settings.GetChildren()) settings.GetOptionalSetting(child.Key);
        var options = new T();
        settings.Bind(options);
        return options;
    }

    // Fails when the section has a setting that isn't one of knownKeys: a misspelt setting would otherwise be ignored.
    public static void EnsureOnlyKnownSettings(this IConfiguration section, params string[] knownKeys)
    {
        var unknownPaths = section.GetChildren()
            .Where(setting => !knownKeys.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
            .Select(setting => setting.Path)
            .ToList();

        if (unknownPaths.Count > 0)
        {
            throw new InvalidOperationException(
                $"{string.Join(", ", unknownPaths)} {(unknownPaths.Count == 1 ? "isn't a setting" : "aren't settings")} Route66 knows. The settings here are: {string.Join(", ", knownKeys)}.");
        }
    }

    public static string GetRequiredSetting(this IConfiguration section, string key)
    {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{section.PathOf(key)} is required.");
        }

        return value!;
    }

    /// <summary>Read an optional scalar. Only an absent key can silently disable a setting.</summary>
    public static string? GetOptionalSetting(this IConfiguration section, string key)
    {
        var setting = section.GetChildren().FirstOrDefault(child => string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
        {
            return null;
        }
        if (setting.GetChildren().Any() || string.IsNullOrWhiteSpace(setting.Value))
        {
            throw new InvalidOperationException($"{setting.Path} must be a non-empty value.");
        }
        return setting.Value;
    }

    /// <summary>An omitted switch is off. A misshapen switch must never silently disable a safeguard.</summary>
    public static bool GetOptionalFlag(this IConfiguration section, string key)
    {
        var setting = section.GetChildren().FirstOrDefault(child => string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
        {
            return false;
        }
        if (setting.GetChildren().Any() || !bool.TryParse(setting.Value, out var enabled))
        {
            throw new InvalidOperationException($"{setting.Path} must be true or false.");
        }
        return enabled;
    }

    // The entries of a list setting, such as Send:0, Send:1, …
    public static IEnumerable<IConfigurationSection> GetEntries(this IConfiguration section, string key)
    {
        return section.GetSection(key).GetChildren();
    }

    /// <summary>Read a dense array of non-empty scalar settings. Only an absent key means an empty list.</summary>
    public static string[] GetOptionalValues(this IConfiguration section, string key)
    {
        var list = section.GetChildren().FirstOrDefault(child => string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase));
        if (list is null) return Array.Empty<string>();
        var values = new List<string>();
        foreach (var child in list.GetChildren())
        {
            if (child.Key != values.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                child.GetChildren().Any() || string.IsNullOrWhiteSpace(child.Value))
                throw new InvalidOperationException($"{list.Path} must be a list of non-empty values.");
            values.Add(child.Value!);
        }
        if (list.Value is not null || values.Count == 0)
            throw new InvalidOperationException($"{list.Path} must be a list of non-empty values.");
        return values.ToArray();
    }

    public static string PathOf(this IConfiguration section, string key)
    {
        return section is IConfigurationSection configurationSection ? ConfigurationPath.Combine(configurationSection.Path, key) : key;
    }
}
