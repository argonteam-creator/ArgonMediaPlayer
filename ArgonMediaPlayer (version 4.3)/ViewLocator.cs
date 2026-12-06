using System;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using ArgonMediaPlayer.ViewModels;

namespace ArgonMediaPlayer;

[RequiresUnreferencedCode(
    "Default implementation of ViewLocator uses reflection and may be affected by trimming.",
    Url = "https://docs.avaloniaui.net/docs/concepts/view-locator")]
public sealed class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null)
            return null;

        string viewModelName = param.GetType().FullName ?? string.Empty;
        string viewName = viewModelName
            .Replace(".ViewModels.", ".Views.", StringComparison.Ordinal)
            .Replace("ViewModel", string.Empty, StringComparison.Ordinal);
        Type? viewType = typeof(ViewLocator).Assembly.GetType(viewName, throwOnError: false);

        return viewType is not null
            ? (Control)Activator.CreateInstance(viewType)!
            : new TextBlock { Text = $"Представление не найдено: {viewName}" };
    }

    public bool Match(object? data) => data is ViewModelBase;
}
