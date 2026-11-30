namespace TimeGuard.Core;

public readonly record struct GuardStatus(long RemainingSeconds, bool IsLocked, bool Night, int CurfewStartHour = 21, int CurfewEndHour = 9, bool CurfewOverridden = false, bool CurfewEnabled = true);

public readonly record struct SubmitResult(bool Accepted, string Message, int AddedMinutes);

/// <summary>
/// Авторитетная логика времени. Потокобезопасна: и тик времени, и обработка
/// кодов от агента идут под одним замком.
///
/// Блокировка выводится из двух правил:
///  - экран заблокирован, когда бюджет времени исчерпан (RemainingSeconds ≤ 0);
///  - ночью (комендантский час, напр. 21:00–09:00) остаток дорасходуется как днём,
///    но продлить его нельзя: коды отклоняются, после исчерпания разблокировать
///    можно ТОЛЬКО мастер-паролем — он снимает запрет до конца этой ночи и
///    останавливает списание.
///
/// Коды привязаны ко времени (см. <see cref="TimeGuardCodec"/>). Защита от
/// повтора — оконная: принятый код запоминается по тегу до истечения его окна.
/// </summary>
public sealed class GuardEngine
{
    private const int MasterSessionMinutes = 120;

    private readonly IGuardStore _store;
    private readonly object _gate = new();
    private readonly GuardConfig _config;
    private readonly TimeGuardCodec _codec;
    private readonly GuardState _state;
    private readonly Func<long> _nowUnix;
    private readonly Func<DateTime> _nowLocal;

    public GuardEngine(
        IGuardStore store,
        GuardConfig config,
        GuardState state,
        Func<long>? nowUnix = null,
        Func<DateTime>? nowLocal = null)
    {
        _store = store;
        _config = config;
        _state = state;
        _state.ConsumedCodes ??= new Dictionary<string, long>();
        _state.UsedBackupCodes ??= new List<string>();
        _codec = new TimeGuardCodec(config.GetSecret(), config.MachineId);
        _nowUnix = nowUnix ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _nowLocal = nowLocal ?? (() => DateTime.Now);
    }

    public GuardStatus Status
    {
        get
        {
            lock (_gate)
            {
                RefreshCurfew();
                return BuildStatus();
            }
        }
    }

    /// <summary>
    /// Списать реально прошедшие секунды (по монотонному счётчику), пока есть
    /// активная сессия и ночной запрет не снят мастер-паролем.
    /// Возвращает статус и флаг перехода в блок.
    /// </summary>
    public (GuardStatus Status, bool JustLocked) Tick(long elapsedSeconds, bool userSessionActive)
    {
        lock (_gate)
        {
            bool wasLocked = IsLocked();
            RefreshCurfew();

            if (userSessionActive && !IsCurfewOverriddenNow() && _state.RemainingSeconds > 0 && elapsedSeconds > 0)
            {
                _state.RemainingSeconds -= elapsedSeconds;
                if (_state.RemainingSeconds < 0)
                {
                    _state.RemainingSeconds = 0;
                }
            }

            bool nowLocked = IsLocked();
            bool justLocked = nowLocked && !wasLocked;
            if (justLocked)
            {
                _store.SaveState(_state);
            }
            return (BuildStatus(), justLocked);
        }
    }

    public SubmitResult SubmitCode(string code)
    {
        lock (_gate)
        {
            RefreshCurfew();
            if (IsCurfewNow())
            {
                return new SubmitResult(false, "Ночью действует только мастер-пароль.", 0);
            }

            // Резервные коды — 10 цифр, без срока действия, одноразовые.
            string digits = new(code?.Where(char.IsDigit).ToArray() ?? Array.Empty<char>());
            if (digits.Length == 10)
            {
                return SubmitBackup(code!);
            }

            long now = _nowUnix();
            CodeVerifyResult r = _codec.Verify(code ?? string.Empty, now);
            switch (r.Status)
            {
                case CodeVerifyStatus.Ok:
                    PruneConsumed(now);
                    if (_state.ConsumedCodes.ContainsKey(r.Tag))
                    {
                        return new SubmitResult(false, "Этот код уже был использован.", 0);
                    }
                    _state.ConsumedCodes[r.Tag] = r.ExpireAtUnix;
                    _state.RemainingSeconds += r.Payload.Minutes * 60L;
                    _store.SaveState(_state);
                    return new SubmitResult(true, $"Добавлено {r.Payload.Minutes} мин.", r.Payload.Minutes);

                case CodeVerifyStatus.BadSignature:
                    return new SubmitResult(false, "Неверный или просроченный код.", 0);
                default:
                    return new SubmitResult(false, "Код не распознан.", 0);
            }
        }
    }

    private SubmitResult SubmitBackup(string code)
    {
        _state.UsedBackupCodes ??= new List<string>();
        if (!_codec.VerifyBackup(code, out int minutes, out string tag))
        {
            return new SubmitResult(false, "Неверный резервный код.", 0);
        }
        if (_state.UsedBackupCodes.Contains(tag))
        {
            return new SubmitResult(false, "Этот резервный код уже был использован.", 0);
        }
        _state.UsedBackupCodes.Add(tag);
        _state.RemainingSeconds += minutes * 60L;
        _store.SaveState(_state);
        return new SubmitResult(true, $"Резервный код: +{minutes} мин.", minutes);
    }

    public SubmitResult SubmitMaster(string password)
    {
        lock (_gate)
        {
            RefreshCurfew();
            bool ok = MasterPassword.Verify(password, _config.MasterHashBase64, _config.MasterSaltBase64);
            if (!ok)
            {
                return new SubmitResult(false, "Неверный мастер-пароль.", 0);
            }

            if (IsCurfewNow())
            {
                // снимаем ночной запрет до конца этой ночи (время ночью не идёт)
                _state.CurfewOverridden = true;
                _store.SaveState(_state);
                return new SubmitResult(true, "Ночной запрет снят до утра.", 0);
            }

            _state.RemainingSeconds += MasterSessionMinutes * 60L;
            _store.SaveState(_state);
            return new SubmitResult(true, $"Мастер-доступ: {MasterSessionMinutes} мин.", MasterSessionMinutes);
        }
    }

    public SubmitResult AddMinutes(int minutes)
    {
        lock (_gate)
        {
            if (minutes is < 1 or > TimeGuardCodec.MaxMinutes)
            {
                return new SubmitResult(false, $"Минуты должны быть в диапазоне 1..{TimeGuardCodec.MaxMinutes}.", 0);
            }
            _state.RemainingSeconds += minutes * 60L;
            _store.SaveState(_state);
            return new SubmitResult(true, $"Добавлено {minutes} мин.", minutes);
        }
    }

    public SubmitResult SetCurfew(bool? enabled, int? startHour, int? endHour)
    {
        if (enabled is not bool on || startHour is not int start || endHour is not int end ||
            start is < 0 or > 23 || end is < 0 or > 23)
        {
            return new SubmitResult(false, "Укажите состояние ночного режима и оба часа в диапазоне от 0 до 23.", 0);
        }
        if (on && start == end)
        {
            return new SubmitResult(false, "Выберите разные часы начала и окончания ночного режима.", 0);
        }

        lock (_gate)
        {
            try
            {
                _store.SaveCurfew(on, start, end);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                return new SubmitResult(false, "Не удалось сохранить расписание на компьютере ребёнка.", 0);
            }
            // Разрешение мастера действует лишь пока продолжается та же ночь.
            bool hadOverride = _state.CurfewOverridden;
            RefreshCurfew();
            _config.CurfewEnabled = on;
            _config.CurfewStartHour = start;
            _config.CurfewEndHour = end;
            RefreshCurfew();
            if (hadOverride && !_state.CurfewOverridden)
            {
                try { _store.SaveState(_state); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                {
                    // Служба повторит запись состояния в очередном периодическом сохранении.
                    return new SubmitResult(true, "Расписание сохранено. Не удалось записать окончание мастер-доступа.", 0);
                }
            }
            return new SubmitResult(true, on
                ? $"Ночной режим установлен с {start:D2}:00 до {end:D2}:00."
                : "Ночной режим выключен.", 0);
        }
    }

    public void Persist()
    {
        lock (_gate)
        {
            _store.SaveState(_state);
        }
    }

    /// <summary>Сбросить оставшееся время в 0 (мгновенная блокировка).</summary>
    public void ResetToZero()
    {
        lock (_gate)
        {
            _state.RemainingSeconds = 0;
            _state.CurfewOverridden = false;
            _store.SaveState(_state);
        }
    }

    // --- внутреннее ---

    private GuardStatus BuildStatus() =>
        new(Math.Max(0, _state.RemainingSeconds), IsLocked(), IsCurfewNow(), _config.CurfewStartHour, _config.CurfewEndHour,
            IsCurfewOverriddenNow(), _config.CurfewEnabled);

    private bool IsLocked() => !IsCurfewOverriddenNow() && _state.RemainingSeconds <= 0;

    /// <summary>Ночь, и запрет на неё снят мастер-паролем: экран открыт, время не идёт.</summary>
    private bool IsCurfewOverriddenNow() => _state.CurfewOverridden && IsCurfewNow();

    private bool IsCurfewNow()
    {
        if (!_config.CurfewEnabled)
        {
            return false;
        }
        int hour = _nowLocal().Hour;
        int start = _config.CurfewStartHour;
        int end = _config.CurfewEndHour;
        if (start == end)
        {
            return false;
        }
        // Интервал через полночь (21..9): ночь, если час >= start ИЛИ час < end.
        return start < end ? (hour >= start && hour < end)
                           : (hour >= start || hour < end);
    }

    /// <summary>Снять флаг ночного разблока, когда ночь закончилась.</summary>
    private void RefreshCurfew()
    {
        if (_state.CurfewOverridden && !IsCurfewNow())
        {
            _state.CurfewOverridden = false;
        }
    }

    private void PruneConsumed(long now)
    {
        if (_state.ConsumedCodes.Count == 0)
        {
            return;
        }
        var expired = _state.ConsumedCodes.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList();
        foreach (string key in expired)
        {
            _state.ConsumedCodes.Remove(key);
        }
    }
}
