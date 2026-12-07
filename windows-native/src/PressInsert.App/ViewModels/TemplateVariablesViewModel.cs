using System.Collections.ObjectModel;
using PressInsert.App.Infrastructure;
using PressInsert.App.Services;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

public sealed class TemplateVariableFieldViewModel : ObservableObject
{
    private string _value;

    public TemplateVariableFieldViewModel(
        string name,
        string initialValue,
        int index,
        IReadOnlyList<string>? choices = null)
    {
        Name = name;
        _value = initialValue;
        Index = index;
        Choices = choices ?? [];
    }

    public string Name { get; }
    public int Index { get; }
    public IReadOnlyList<string> Choices { get; }
    public bool HasChoices => Choices.Count > 0;
    public bool IsFreeText => !HasChoices;
    public string PlaceholderDisplay => $"{{{{{Name}}}}}";
    public string AutomationId => $"TemplateVarInput_{Name}";

    /// <summary>
    /// Preserves leading/trailing whitespace verbatim per upstream template spec.
    /// </summary>
    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value ?? string.Empty);
    }
}

public sealed class TemplateVariablesViewModel : ObservableObject
{
    public TemplateVariablesViewModel(
        IReadOnlyList<string> variableNames,
        TemplateSessionMemory sessionMemory,
        string? targetContextTitle = null)
    {
        TargetContextTitle = targetContextTitle;
        for (var i = 0; i < variableNames.Count; i++)
        {
            var name = variableNames[i];
            Fields.Add(new TemplateVariableFieldViewModel(name, sessionMemory.GetOrDefault(name), i));
        }
    }

    public TemplateVariablesViewModel(
        IReadOnlyList<TemplateVariableSpec> variableSpecs,
        TemplateSessionMemory sessionMemory,
        string? targetContextTitle = null)
    {
        TargetContextTitle = targetContextTitle;
        for (var i = 0; i < variableSpecs.Count; i++)
        {
            var spec = variableSpecs[i];
            var remembered = sessionMemory.GetOrDefault(spec.Name);
            string initial;
            if (!string.IsNullOrEmpty(remembered))
            {
                initial = spec.HasChoices && !spec.Choices.Contains(remembered, StringComparer.Ordinal)
                    ? (spec.DefaultValue ?? spec.Choices[0])
                    : remembered;
            }
            else if (spec.DefaultValue is not null)
            {
                initial = spec.DefaultValue;
            }
            else if (spec.HasChoices)
            {
                initial = spec.Choices[0];
            }
            else
            {
                initial = string.Empty;
            }

            Fields.Add(new TemplateVariableFieldViewModel(spec.Name, initial, i, spec.Choices));
        }
    }

    public string? TargetContextTitle { get; }

    public ObservableCollection<TemplateVariableFieldViewModel> Fields { get; } = [];

    public IReadOnlyDictionary<string, string> BuildValues()
    {
        var dict = new Dictionary<string, string>(Fields.Count, StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            dict[field.Name] = field.Value;
        }
        return dict;
    }
}
