using GMZOpt.Helpers;
using GMZOpt.Services;

namespace GMZOpt.ViewModels;

/// <summary>
/// ViewModel de cada cartão individual da Grelha de Ajustes de Sistema V2,
/// incluindo switch de ativação e link expansível informativo "Não recomendado se...".
/// </summary>
public sealed class SystemTweakCardViewModel : ObservableObject
{
    private readonly Func<SystemTweakCardViewModel, bool, Task> _onToggleChangedAsync;
    private bool _isEnabled;
    private bool _isCautionVisible;
    private bool _suppressCallback;

    public SystemTweakCardViewModel(
        SystemTweakDefinition definition,
        bool initialEnabled,
        Func<SystemTweakCardViewModel, bool, Task> onToggleChangedAsync)
    {
        Definition = definition;
        _isEnabled = initialEnabled;
        _onToggleChangedAsync = onToggleChangedAsync;

        ToggleCautionInfoCommand = new RelayCommand(_ => IsCautionVisible = !IsCautionVisible);
    }

    public SystemTweakDefinition Definition { get; }
    public SystemTweakId Id => Definition.Id;
    public string Title => Definition.Title;
    public string Description => Definition.Description;
    public string NotRecommendedIfText => Definition.NotRecommendedIfText;

    public RelayCommand ToggleCautionInfoCommand { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value) && !_suppressCallback)
            {
                _ = _onToggleChangedAsync(this, value);
            }
        }
    }

    public bool IsCautionVisible
    {
        get => _isCautionVisible;
        set
        {
            if (SetProperty(ref _isCautionVisible, value))
            {
                OnPropertyChanged(nameof(CautionLinkLabel));
            }
        }
    }

    public string CautionLinkLabel => IsCautionVisible
        ? "▾ Ocultar aviso"
        : "ℹ️ Não recomendado se...";

    public void SetEnabledSilently(bool value)
    {
        _suppressCallback = true;
        try
        {
            IsEnabled = value;
        }
        finally
        {
            _suppressCallback = false;
        }
    }
}
