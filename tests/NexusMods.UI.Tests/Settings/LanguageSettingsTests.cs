using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Controls.Settings.SettingEntries;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Settings;
using NexusMods.Sdk.Settings;
using NexusMods.UI.Sdk.Settings;

namespace NexusMods.UI.Tests.Settings;

public class LanguageSettingsTests(IServiceProvider provider) : AUiTest(provider)
{
    private static readonly string[] TranslatedCultures = ["de", "fr", "it", "pl", "pt-BR", "ru", "tr-TR", "uk"];

    [Theory]
    [InlineData("fr-FR", "fr-FR")]
    [InlineData("de-AT", "de-AT")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("es-ES", "en")]
    [InlineData("pt-PT", "en")]
    [InlineData("", "en")] // LANG=C
    public void DefaultLanguage_IsAlwaysOneOfTheChoices(string systemCulture, string expected)
    {
        LanguageSettings.GetDefaultCulture(CultureInfo.GetCultureInfo(systemCulture)).Name.Should().Be(expected);
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("")]
    public async Task UnlistedLanguage_IsKeptUntilTheUserPicksAnother(string current)
    {
        await OnUi(() =>
        {
            var viewModel = CreateLanguageSelection(CultureInfo.GetCultureInfo(current));
            using var _ = viewModel.Activator.Activate();

            viewModel.SelectedItemIndex.Should().Be(-1);
            viewModel.ValueContainer.HasChanged.Should().BeFalse();

            viewModel.SelectedItemIndex = Array.IndexOf(viewModel.DisplayItems, "Polski");
            viewModel.ValueContainer.HasChanged.Should().BeTrue();
            viewModel.SingleValueMultipleChoiceContainer.CurrentValue.Should().Be(CultureInfo.GetCultureInfo("pl"));

            viewModel.ValueContainer.ResetToPrevious();
            viewModel.SelectedItemIndex.Should().Be(-1);
            viewModel.ValueContainer.HasChanged.Should().BeFalse();
        });
    }

    [Fact]
    public void EveryTranslationCanBeChosen()
    {
        foreach (var name in TranslatedCultures)
        {
            var culture = CultureInfo.GetCultureInfo(name);
            Language.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false).Should().NotBeNull();
            CreateLanguageSelection(culture).SelectedItemIndex.Should().BeGreaterOrEqualTo(0, because: $"the app is translated into {name}");
        }
    }

    [Fact]
    public void TranslationsKeepThePlaceholders()
    {
        var english = GetTexts(CultureInfo.InvariantCulture);
        foreach (var name in TranslatedCultures)
        {
            foreach (var (key, text) in GetTexts(CultureInfo.GetCultureInfo(name)))
            {
                if (!english.TryGetValue(key, out var englishText)) continue;
                GetPlaceholders(text).Should().BeEquivalentTo(GetPlaceholders(englishText), because: $"{key} is used with values in {name}");
            }
        }

        return;

        static Dictionary<string, string> GetTexts(CultureInfo culture) => Language.ResourceManager
            .GetResourceSet(culture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .Where(entry => entry.Value is string)
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);

        static string[] GetPlaceholders(string text) => Regex.Matches(text, @"\{(\d+)").Select(match => match.Groups[1].Value).Distinct().ToArray();
    }

    private SettingComboBoxViewModel CreateLanguageSelection(CultureInfo current)
    {
        var config = Provider.GetRequiredService<ISettingsManager>().Configs[typeof(LanguageSettings)].Properties.Single();
        return new SettingComboBoxViewModel(new SingleValueMultipleChoiceContainer(
            value: current,
            defaultValue: current,
            config: config,
            options: (SingleValueMultipleChoiceContainerOptions)config.ContainerOptions!
        ));
    }
}
