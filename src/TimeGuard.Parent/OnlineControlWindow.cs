using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using TimeGuard.Core;

namespace TimeGuard.Parent;

public sealed class OnlineControlWindow : Window
{
    private readonly ParentStore _store;
    private readonly ParentConfig _config;
    private readonly ParentOnlineServer _server;
    private readonly TextBox _host;
    private readonly TextBlock _status;
    private readonly TextBlock _timer;
    private readonly UniformGrid _commands = new() { Columns = 4, Margin = new Thickness(0, 0, 0, 10) };
    private readonly CheckBox _curfewEnabled = new() { Content = "Включён", VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _startHour = HourPicker("Начало ночного режима");
    private readonly ComboBox _endHour = HourPicker("Окончание ночного режима");
    private readonly Button _saveCurfew;
    private readonly TextBlock _curfewHint = new() { Foreground = Brushes.SlateGray, TextWrapping = TextWrapping.Wrap };
    private (bool Enabled, int Start, int End)? _clientCurfew;
    private bool _busy;
    private bool _closed;

    private (bool Enabled, int Start, int End) EditedCurfew =>
        (_curfewEnabled.IsChecked == true, _startHour.SelectedIndex, _endHour.SelectedIndex);
    private bool HasCurfewEdits => _clientCurfew.HasValue && _clientCurfew.Value != EditedCurfew;

    public OnlineControlWindow(ParentStore store, ParentConfig config, ParentOnlineServer server)
    {
        _store = store;
        _config = config;
        _server = server;
        Title = $"Онлайн-управление — {config.ClientLabel}";
        Width = 560;
        MaxHeight = SystemParameters.WorkArea.Height;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Онлайн-управление клиентом", FontSize = 25, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = "Команды работают даже при заблокированном экране клиента.", Margin = new Thickness(0, 6, 0, 16), Foreground = Brushes.SlateGray, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Имя или IP компьютера ребёнка", Margin = new Thickness(0, 0, 0, 5) });
        _host = new TextBox
        {
            Text = config.ClientHost, FontSize = 17, Padding = new Thickness(8),
            ToolTip = "Заполняется автоматически, когда компьютер ребёнка найден в локальной сети. Можно ввести вручную: IP или имя ПК.",
        };
        panel.Children.Add(_host);

        _timer = new TextBlock { Text = "Статус ещё не запрошен", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 14) };
        panel.Children.Add(_timer);
        _status = new TextBlock { Text = "", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0), Foreground = Brushes.DarkSlateGray };

        _commands.Children.Add(Command("Обновить", () => ControlAsync("status")));
        _commands.Children.Add(Command("+15 минут", () => ControlAsync("add", 15)));
        _commands.Children.Add(Command("+30 минут", () => ControlAsync("add", 30)));
        _commands.Children.Add(Command("Сбросить", () => ControlAsync("reset")));
        panel.Children.Add(_commands);

        panel.Children.Add(new TextBlock { Text = "Ночной режим", FontSize = 17, FontWeight = FontWeights.SemiBold });
        var schedule = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        schedule.Children.Add(_curfewEnabled);
        schedule.Children.Add(new Label { Content = "С", Target = _startHour, VerticalAlignment = VerticalAlignment.Center });
        schedule.Children.Add(_startHour);
        schedule.Children.Add(new Label { Content = "до", Target = _endHour, VerticalAlignment = VerticalAlignment.Center });
        schedule.Children.Add(_endHour);
        _saveCurfew = Command("Сохранить", () => ControlAsync("setCurfew"));
        schedule.Children.Add(_saveCurfew);
        panel.Children.Add(schedule);
        _curfewHint.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(_curfewHint);
        _curfewEnabled.Checked += (_, _) => UpdateCurfewEditor();
        _curfewEnabled.Unchecked += (_, _) => UpdateCurfewEditor();
        _startHour.SelectionChanged += (_, _) => UpdateCurfewEditor();
        _endHour.SelectionChanged += (_, _) => UpdateCurfewEditor();
        ClearCurfew("Расписание появится после получения статуса.");

        var history = new Button { Content = "Открыть историю", FontSize = 16, Padding = new Thickness(10), Margin = new Thickness(0, 2, 0, 0) };
        history.Click += (_, _) => new HistoryWindow(_store, _config) { Owner = this }.ShowDialog();
        panel.Children.Add(history);
        panel.Children.Add(new TextBlock { Text = "Запросы времени от клиента", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6) });
        var requests = new StackPanel();
        panel.Children.Add(requests);
        void AddRequest(PendingOnlineRequest request)
        {
            Dispatcher.Invoke(() =>
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = $"+{request.Minutes} мин. {request.Reason}", VerticalAlignment = VerticalAlignment.Center });
                var approve = new Button { Content = "Одобрить", Margin = new Thickness(6, 0, 0, 0) };
                var reject = new Button { Content = "Отклонить", Margin = new Thickness(6, 0, 0, 0) };
                async Task ResolveAsync(bool accepted)
                {
                    approve.IsEnabled = reject.IsEnabled = false;
                    if (accepted) _status.Text = $"Добавляем +{request.Minutes} мин. на компьютере ребёнка…";
                    OnlineTimeResponse? response = await _server.ResolveAsync(request.Id, accepted);
                    row.Visibility = Visibility.Collapsed;
                    if (response is null)
                    {
                        _status.Foreground = Brushes.DarkSlateGray;
                        _status.Text = "Запрос уже не актуален: истёк срок ожидания.";
                        return;
                    }
                    _status.Foreground = accepted && !response.Accepted ? Brushes.Firebrick : Brushes.DarkSlateGray;
                    _status.Text = response.Message;
                    if (response.Accepted) _timer.Text = $"Осталось: {Format(response.RemainingSeconds)}";
                }
                approve.Click += async (_, _) => await ResolveAsync(true);
                Grid.SetColumn(approve, 1); row.Children.Add(approve);
                reject.Click += async (_, _) => await ResolveAsync(false);
                Grid.SetColumn(reject, 2); row.Children.Add(reject);
                requests.Children.Add(row);
            });
        }
        foreach (PendingOnlineRequest pending in _server.Pending) AddRequest(pending);
        _server.RequestReceived += AddRequest;
        bool manualHost = false;
        bool discovering = false;
        _host.TextChanged += (_, _) =>
        {
            manualHost = !discovering && !string.IsNullOrWhiteSpace(_host.Text);
            ClearCurfew("Нажмите «Обновить», чтобы получить расписание.");
            _timer.Text = "Статус ещё не запрошен";
        };
        void OnDiscovered(string host) => Dispatcher.InvokeAsync(async () =>
        {
            if (_closed || _busy || manualHost || HasCurfewEdits || string.Equals(_host.Text.Trim(), host, StringComparison.Ordinal)) return;
            discovering = true;
            _host.Text = host;
            discovering = false;
            await ControlAsync("status");
        });
        _server.ClientDiscovered += OnDiscovered;
        panel.Children.Add(_status);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_host.Text))
            {
                _status.Foreground = Brushes.DarkSlateGray;
                _status.Text = "Ищем компьютер ребёнка в локальной сети… Обычно это занимает до 10 секунд. " +
                               "Если адрес не появился, введите IP или имя ПК вручную и нажмите любую команду.";
                return;
            }
            await ControlAsync("status");
        };
        Closed += (_, _) => { _closed = true; _server.RequestReceived -= AddRequest; _server.ClientDiscovered -= OnDiscovered; };
    }

    private Button Command(string text, Func<Task> action)
    {
        var button = new Button { Content = text, FontSize = 16, Padding = new Thickness(8), Margin = new Thickness(3) };
        button.Click += async (_, _) => await action();
        return button;
    }

    private static ComboBox HourPicker(string name)
    {
        var picker = new ComboBox
        {
            ItemsSource = Enumerable.Range(0, 24).Select(hour => $"{hour:D2}:00").ToArray(),
            MinWidth = 72, FontSize = 15, VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(picker, name);
        return picker;
    }

    private void ClearCurfew(string message)
    {
        _clientCurfew = null;
        _curfewEnabled.IsChecked = false;
        _startHour.SelectedIndex = _endHour.SelectedIndex = -1;
        _curfewHint.Text = message;
        UpdateCurfewEditor();
    }

    private void UpdateCurfewEditor()
    {
        bool editable = !_busy && _clientCurfew.HasValue;
        var draft = EditedCurfew;
        bool valid = !draft.Enabled || draft.Start != draft.End;
        _curfewEnabled.IsEnabled = editable;
        _startHour.IsEnabled = _endHour.IsEnabled = editable && draft.Enabled;
        _saveCurfew.IsEnabled = editable && valid && HasCurfewEdits;
        if (_clientCurfew.HasValue)
        {
            _curfewHint.Text = valid ? "По местному времени компьютера ребёнка." : "Выберите разные часы начала и окончания.";
        }
    }

    private async Task ControlAsync(string action, int minutes = 0)
    {
        if (_busy || _closed) return;
        var command = new OnlineControlCommand { Action = action, Minutes = minutes };
        if (action == "setCurfew")
        {
            if (!_saveCurfew.IsEnabled) return;
            (command.CurfewEnabled, command.CurfewStartHour, command.CurfewEndHour) = EditedCurfew;
        }
        _busy = true;
        _host.IsEnabled = _commands.IsEnabled = false;
        UpdateCurfewEditor();
        try
        {
            string host = _host.Text.Trim();
            OnlineControlResult result = await HistoryClient.ControlAsync(_config, host, command, CancellationToken.None);
            if (_closed) return;
            if (result.CurfewEnabled is bool enabled && result.CurfewStartHour is int start and >= 0 and <= 23 &&
                result.CurfewEndHour is int end and >= 0 and <= 23)
            {
                bool keepEdits = HasCurfewEdits && !(action == "setCurfew" && result.Accepted);
                _clientCurfew = (enabled, start, end);
                if (!keepEdits)
                {
                    _curfewEnabled.IsChecked = enabled;
                    _startHour.SelectedIndex = start;
                    _endHour.SelectedIndex = end;
                }
            }
            else
            {
                ClearCurfew("Для настройки ночного режима обновите TimeGuard на компьютере ребёнка.");
            }
            _timer.Text = $"Осталось: {Format(result.RemainingSeconds)}";
            _status.Foreground = result.Accepted ? Brushes.DarkSlateGray : Brushes.Firebrick;
            _status.Text = result.Message;
            if (_config.ClientHost != host)
            {
                _config.ClientHost = host;
                _store.Save(_config);
            }
        }
        catch (Exception ex)
        {
            _status.Foreground = Brushes.Firebrick;
            _status.Text = $"Не удалось связаться с клиентом: {ex.Message}";
        }
        finally
        {
            _busy = false;
            _host.IsEnabled = _commands.IsEnabled = true;
            UpdateCurfewEditor();
        }
    }

    private static string Format(long seconds) => $"{Math.Max(0, seconds) / 3600:D2}:{Math.Max(0, seconds) % 3600 / 60:D2}:{Math.Max(0, seconds) % 60:D2}";
}
