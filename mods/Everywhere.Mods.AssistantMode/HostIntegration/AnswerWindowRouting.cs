using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Everywhere.ViewModels;
using ShadUI;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Routes commands on the shared chat view model to the visible answer window. ReactiveViewModelBase.Bind
/// resolves these three hosts on Loaded and caches them until Unloaded. Hiding a desktop window keeps it
/// loaded, so a second Bind would leave dialogs behind the hidden chat and steal its lifetime on close.
/// </summary>
internal sealed class AnswerWindowRouting : IDisposable
{
    private readonly ReactiveViewModelBase _model;
    private readonly TopLevel _window;
    private readonly TopLevel? _previousWindow;
    private readonly DialogHost? _previousDialog;
    private readonly ToastHost? _previousToast;

    public AnswerWindowRouting(ChatWindowViewModel model, TopLevel window, DialogHost dialog, ToastHost toast)
    {
        _model = model;
        _window = window;

        // Resolve every accessor before changing anything. A host revision can then fail without a partial binding.
        _previousWindow = Window(model);
        _previousDialog = Dialog(model);
        _previousToast = Toast(model);
        Window(model) = window;
        Dialog(model) = dialog;
        Toast(model) = toast;
    }

    public void Dispose()
    {
        if (Window(_model) != _window) return;

        Window(_model) = _previousWindow;
        Dialog(_model) = _previousDialog;
        Toast(_model) = _previousToast;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_topLevel")]
    private static extern ref TopLevel? Window(ReactiveViewModelBase model);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dialogHost")]
    private static extern ref DialogHost? Dialog(ReactiveViewModelBase model);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_toastHost")]
    private static extern ref ToastHost? Toast(ReactiveViewModelBase model);
}
