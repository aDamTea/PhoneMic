// PhoneMic for Windows - every text the user sees, in English and Russian.
//
// Each key maps to { English, Russian }. L.Apply copies the texts of the chosen language into the
// application resources, where XAML picks them up as {DynamicResource S_Key} (so a language change
// updates open windows at once); code reads them with L.T and L.F. Texts with {0}, {1} are format strings.

using System.Globalization;
using System.Windows;

namespace PhoneMic;

/// <summary>
/// UI texts in English and Russian. XAML uses {DynamicResource S_Key}; code uses L.T("S_Key").
/// </summary>
public static class L
{
    /// <summary>
    /// Column of the language in use: 0 English, 1 Russian.
    /// </summary>
    private static int _index;

    /// <summary>
    /// All texts by key: { English, Russian }.
    /// </summary>
    private static readonly Dictionary<string, string[]> Texts = new()
    {
        ["S_FindPhone"] = new[] { "Find phone", "Найти телефон" },
        ["S_HintWifi"] = new[] { "Phone and PC on the same network. Start PhoneMic on the phone, then press Connect. The first time, tap Allow on the phone.", "Телефон и ПК в одной сети. Запустите PhoneMic на телефоне и нажмите «Подключить». В первый раз подтвердите на телефоне." },
        ["S_HintUsb"] = new[] { "Plug the phone in with USB debugging on, start PhoneMic on the phone, then press Connect.", "Подключите телефон с включённой отладкой по USB, запустите PhoneMic на телефоне и нажмите «Подключить»." },
        ["S_HintDirect"] = new[] { "On the phone open the Direct tab and create the group. Join that Wi-Fi network on this PC, then press Connect.", "На телефоне откройте вкладку Direct и создайте группу. Подключите ПК к этой сети Wi-Fi и нажмите «Подключить»." },
        ["S_HintBt"] = new[] { "Fallback for when there is no cable or Wi-Fi: expect a high delay (0.3–0.8 s) and occasional stutter. Pair the phone with this PC in Windows Bluetooth settings once, start PhoneMic on the phone, then press Connect.", "Запасной вариант, когда нет кабеля и Wi-Fi: задержка большая (0,3–0,8 с), звук может прерываться. Один раз выполните сопряжение телефона с ПК в настройках Bluetooth, запустите PhoneMic на телефоне и нажмите «Подключить»." },
        ["S_VirtualMic"] = new[] { "Virtual microphone", "Виртуальный микрофон" },
        ["S_Refresh"] = new[] { "Refresh", "Обновить" },
        ["S_CableReady"] = new[] { "The phone is played into the virtual cable. In Discord, Zoom, OBS and other programs choose \"{0}\" as the microphone.", "Звук телефона идёт в виртуальный кабель. В Discord, Zoom, OBS и других программах выберите микрофон «{0}»." },
        ["S_CableOther"] = new[] { "The phone is played to \"{1}\", not into the virtual cable. To use it as a microphone, choose the virtual cable in the list; other programs then take \"{0}\" as the microphone.", "Звук телефона сейчас идёт на «{1}», а не в виртуальный кабель. Чтобы использовать телефон как микрофон, выберите в списке виртуальный кабель; в других программах тогда выбирайте микрофон «{0}»." },
        ["S_CableMissing"] = new[] { "Other programs cannot use the phone as a microphone yet. Windows only gets a new microphone from a driver, so install the free VB-CABLE once. It adds a virtual cable: PhoneMic plays the phone into \"CABLE Input\", and Discord, Zoom or OBS record it from \"CABLE Output\". After installing, press the refresh button here (\"CABLE Input\" is then chosen automatically) and pick \"CABLE Output\" as the microphone in your program. Until then the phone is only heard through the speakers selected above.", "Пока другие программы не могут использовать телефон как микрофон. Новый микрофон в Windows появляется только через драйвер, поэтому один раз установите бесплатный VB-CABLE. Он добавляет виртуальный кабель: PhoneMic подаёт звук телефона на «CABLE Input», а Discord, Zoom или OBS записывают его с «CABLE Output». После установки нажмите здесь кнопку обновления («CABLE Input» выберется автоматически) и укажите «CABLE Output» как микрофон в своей программе. До этого телефон слышен только через выбранные выше динамики." },
        ["S_CableInstallHint"] = new[] { "Other programs cannot use the phone as a microphone yet. Windows only gets a new microphone from a driver: press the button to install the free virtual cable (open source, Windows asks for permission once). PhoneMic then plays the phone into \"Unitra Speaker\", and Discord, Zoom or OBS record it from \"Unitra Microphone\". Until then the phone is only heard through the speakers selected above.", "Пока другие программы не могут использовать телефон как микрофон. Новый микрофон в Windows появляется только через драйвер: нажмите кнопку, чтобы установить бесплатный виртуальный кабель (открытый код, Windows один раз спросит разрешение). PhoneMic будет подавать звук телефона на «Unitra Speaker», а Discord, Zoom или OBS — записывать его с «Unitra Microphone». До этого телефон слышен только через выбранные выше динамики." },
        ["S_CableInstall"] = new[] { "Install virtual microphone", "Установить виртуальный микрофон" },
        ["S_CableInstalling"] = new[] { "Installing the driver — confirm the Windows prompt…", "Установка драйвера — подтвердите запрос Windows…" },
        ["S_CableInstallFailed"] = new[] { "The driver could not be installed (code {0}). Details are in phonemic.log. VB-CABLE works as well: ", "Не удалось установить драйвер (код {0}). Подробности в phonemic.log. Также подойдёт VB-CABLE: " },
        ["S_CableRemove"] = new[] { "Remove virtual cable driver", "Удалить драйвер виртуального кабеля" },
        ["S_GetCable"] = new[] { "Get VB-CABLE", "Скачать VB-CABLE" },
        ["S_HearMyself"] = new[] { "Hear myself", "Слышать себя" },
        ["S_HearMyselfDesc"] = new[] { "Also play the phone through this PC's default speakers or headphones", "Также воспроизводить звук телефона через динамики или наушники ПК по умолчанию" },
        ["S_Connect"] = new[] { "Connect", "Подключить" },
        ["S_Disconnect"] = new[] { "Disconnect", "Отключить" },
        ["S_Mute"] = new[] { "Mute ({0})", "Выключить микрофон ({0})" },
        ["S_Unmute"] = new[] { "Unmute ({0})", "Включить микрофон ({0})" },
        ["S_MuteShort"] = new[] { "Mute", "Без звука" },
        ["S_UnmuteShort"] = new[] { "Unmute", "Со звуком" },
        ["S_CustomColour"] = new[] { "Your own colour", "Свой цвет" },
        ["S_Vivid"] = new[] { "Colour intensity", "Насыщенность цвета" },
        ["S_Tint"] = new[] { "Background tint", "Оттенок фона" },
        ["S_Round"] = new[] { "Corner roundness", "Скругление углов" },
        ["S_Black"] = new[] { "Pure black in the dark theme", "Чёрный фон в тёмной теме" },
        ["S_DelayTip"] = new[] { "Estimated delay from the phone's microphone to this PC. Green up to 150 ms, orange up to 250 ms, red above.", "Примерная задержка от микрофона телефона до ПК. Зелёный — до 150 мс, оранжевый — до 250 мс, красный — больше." },
        ["S_LossTip"] = new[] { "Audio lost in the last 10 seconds: sound that never arrived, or arrived too late after the connection stood still and was skipped to keep the delay low. One or two missing packets in a row are patched over inaudibly and do not count. Green under 0.5 %, orange under 3 %, red above.", "Потери звука за последние 10 секунд: звук, который не дошёл или пришёл слишком поздно после заминки связи и был пропущен, чтобы задержка оставалась малой. Один-два потерянных пакета подряд восстанавливаются неслышно и не считаются. Зелёный — меньше 0,5 %, оранжевый — меньше 3 %, красный — больше." },
        ["S_Ms"] = new[] { "ms", "мс" },
        ["S_BatteryTip"] = new[] { "Phone battery", "Батарея телефона" },
        ["S_Volume"] = new[] { "Phone volume", "Громкость телефона" },
        ["S_Battery"] = new[] { "Phone battery {0} %", "Батарея телефона {0} %" },
        ["S_Unstable"] = new[] { "Unstable connection", "Нестабильное соединение" },
        ["S_HotkeyChange"] = new[] { "Shortcut: {0} — click to change", "Сочетание: {0} — нажмите, чтобы изменить" },
        ["S_HotkeySet"] = new[] { "No shortcut yet — click to set one", "Сочетание не задано — нажмите, чтобы задать" },
        ["S_MutePlain"] = new[] { "Mute", "Выключить микрофон" },
        ["S_UnmutePlain"] = new[] { "Unmute", "Включить микрофон" },
        ["S_HotkeyPress"] = new[] { "Press the new shortcut… (Esc cancels)", "Нажмите новое сочетание… (Esc — отмена)" },
        ["S_Ptt"] = new[] { "Push to talk", "Режим рации" },
        ["S_PttDesc"] = new[] { "Hold the shortcut to talk; the rest of the time this PC holds the sound back, so pressing and letting go work at once", "Удерживайте сочетание, чтобы говорить; в остальное время этот ПК не пропускает звук, поэтому нажатие и отпускание срабатывают сразу" },
        ["S_About"] = new[] { "About PhoneMic", "О программе" },
        ["S_AboutText"] = new[] { "Uses an Android phone as this PC's microphone, over Wi-Fi, USB, Wi-Fi Direct or Bluetooth. The phone app must be the same version.", "Делает телефон Android микрофоном этого ПК — по Wi-Fi, USB, Wi-Fi Direct или Bluetooth. Приложение на телефоне должно быть той же версии." },
        ["S_AboutLicence"] = new[] { "© 2026 the PhoneMic authors. Free software under the MIT licence.", "© 2026 авторы PhoneMic. Свободная программа под лицензией MIT." },
        ["S_AboutCredits"] = new[] { "Built on NAudio, Concentus (Opus), RNNoise, WebRTC audio processing, QRCoder, adb and the Unitra virtual audio driver; each keeps its own licence (see THIRD_PARTY_NOTICES.md in the source).", "Использует NAudio, Concentus (Opus), RNNoise, обработку звука WebRTC, QRCoder, adb и виртуальный аудиодрайвер Unitra; у каждого своя лицензия (см. THIRD_PARTY_NOTICES.md в исходниках)." },
        ["S_AboutLog"] = new[] { "Open the log folder", "Открыть папку с журналом" },
        ["S_PttHold"] = new[] { "Push to talk — hold {0} to talk", "Режим рации — удерживайте {0}, чтобы говорить" },
        ["S_Disconnected"] = new[] { "Disconnected", "Отключено" },
        ["S_Settings"] = new[] { "Settings", "Настройки" },
        ["S_Back"] = new[] { "Back", "Назад" },
        ["S_Theme"] = new[] { "Theme", "Тема" },
        ["S_ThemeSystem"] = new[] { "Same as Windows", "Как в Windows" },
        ["S_ThemeLight"] = new[] { "Light", "Светлая" },
        ["S_ThemeDark"] = new[] { "Dark", "Тёмная" },
        ["S_Palette"] = new[] { "Palette", "Палитра" },
        ["S_Language"] = new[] { "Language", "Язык" },
        ["S_LangAuto"] = new[] { "Same as Windows", "Как в Windows" },
        ["S_Behaviour"] = new[] { "Behaviour", "Поведение" },
        ["S_AutoConnect"] = new[] { "Connect when PhoneMic starts", "Подключаться при запуске PhoneMic" },
        ["S_StartWithWindows"] = new[] { "Start with Windows (in the tray)", "Запускать вместе с Windows (в трее)" },
        ["S_CloseToTray"] = new[] { "Keep running in the tray when closed", "При закрытии сворачивать в трей" },
        ["S_Reconnect"] = new[] { "Reconnect automatically", "Переподключаться автоматически" },
        ["S_Hotkey"] = new[] { "Mute shortcut that works in any app", "Сочетание клавиш для микрофона в любой программе" },
        ["S_MuteSound"] = new[] { "Sound on the speakers when the shortcut mutes or unmutes", "Звук в динамиках, когда сочетание клавиш включает или выключает микрофон" },
        ["S_NoiseStrength"] = new[] { "Strength {0} %", "Сила {0} %" },
        ["S_NoiseGate"] = new[] { "Noise suppression", "Шумоподавление" },
        ["S_NoiseGateDesc"] = new[] { "RNNoise: removes background noise and keeps the voice", "RNNoise: убирает фоновый шум и оставляет голос" },
        ["S_DriverRemoved"] = new[] { "The driver was removed", "Драйвер удалён" },
        ["S_SetupTitle"] = new[] { "Install PhoneMic", "Установка PhoneMic" },
        ["S_SetupUpdateTitle"] = new[] { "Update PhoneMic", "Обновление PhoneMic" },
        ["S_SetupSubtitle"] = new[] { "Your Android phone as a microphone for this PC", "Телефон Android как микрофон для этого компьютера" },
        ["S_SetupFolder"] = new[] { "Install to", "Папка установки" },
        ["S_SetupBrowse"] = new[] { "Browse…", "Обзор…" },
        ["S_SetupDesktop"] = new[] { "Desktop shortcut", "Ярлык на рабочем столе" },
        ["S_SetupStartMenu"] = new[] { "Start menu shortcut", "Ярлык в меню «Пуск»" },
        ["S_SetupDriver"] = new[] { "Install the virtual microphone driver", "Установить драйвер виртуального микрофона" },
        ["S_SetupDriverDesc"] = new[] { "Lets Discord, Zoom, OBS and other programs use the phone as a microphone. Windows asks for administrator permission once.", "Позволяет Discord, Zoom, OBS и другим программам использовать телефон как микрофон. Windows один раз запросит права администратора." },
        ["S_SetupLaunch"] = new[] { "Start PhoneMic when done", "Запустить PhoneMic после установки" },
        ["S_SetupInstall"] = new[] { "Install", "Установить" },
        ["S_SetupUpdate"] = new[] { "Update", "Обновить" },
        ["S_SetupCancel"] = new[] { "Cancel", "Отмена" },
        ["S_SetupFinish"] = new[] { "Finish", "Готово" },
        ["S_SetupClose"] = new[] { "Close", "Закрыть" },
        ["S_SetupStepClose"] = new[] { "Closing PhoneMic…", "Закрытие PhoneMic…" },
        ["S_SetupStepCopy"] = new[] { "Copying files…", "Копирование файлов…" },
        ["S_SetupStepShortcuts"] = new[] { "Creating shortcuts…", "Создание ярлыков…" },
        ["S_SetupStepDriver"] = new[] { "Installing the driver — confirm the Windows prompt…", "Установка драйвера — подтвердите запрос Windows…" },
        ["S_SetupDone"] = new[] { "PhoneMic is installed.", "PhoneMic установлен." },
        ["S_SetupDoneNoDriver"] = new[] { "PhoneMic is installed. The driver was not installed; you can install it later from the main window.", "PhoneMic установлен. Драйвер не был установлен; его можно установить позже из главного окна." },
        ["S_SetupError"] = new[] { "Installation failed: {0} Choose a folder you can write to and try again.", "Не удалось установить: {0} Выберите папку, доступную для записи, и повторите." },
        ["S_UnTitle"] = new[] { "Remove PhoneMic", "Удаление PhoneMic" },
        ["S_UnSubtitle"] = new[] { "The app, its shortcuts and its entry in Windows will be removed", "Будут удалены приложение, его ярлыки и запись в Windows" },
        ["S_UnDriver"] = new[] { "Also remove the virtual microphone driver", "Также удалить драйвер виртуального микрофона" },
        ["S_UnDriverDesc"] = new[] { "“Unitra Speaker” and “Unitra Microphone” disappear. Windows asks for administrator permission.", "Устройства «Unitra Speaker» и «Unitra Microphone» исчезнут. Windows запросит права администратора." },
        ["S_UnData"] = new[] { "Also delete my settings", "Также удалить мои настройки" },
        ["S_UnDataDesc"] = new[] { "Theme, options, the paired phone and the log", "Тема, параметры, сопряжённый телефон и журнал" },
        ["S_UnRemove"] = new[] { "Remove", "Удалить" },
        ["S_UnStepDriver"] = new[] { "Removing the driver — confirm the Windows prompt…", "Удаление драйвера — подтвердите запрос Windows…" },
        ["S_UnStepFiles"] = new[] { "Removing shortcuts and settings…", "Удаление ярлыков и параметров…" },
        ["S_UnDone"] = new[] { "PhoneMic was removed.", "PhoneMic удалён." },
        ["S_Advanced"] = new[] { "Advanced audio settings", "Дополнительные настройки звука" },
        ["S_Echo"] = new[] { "Echo cancellation", "Подавление эха" },
        ["S_EchoDesc"] = new[] { "Removes sound from this PC's speakers that the phone picks up", "Убирает звук из динамиков этого ПК, который улавливает телефон" },
        ["S_Reverb"] = new[] { "Reverb reduction", "Уменьшение реверберации" },
        ["S_ReverbDesc"] = new[] { "Shortens the room's echo after each sound", "Сокращает отзвук комнаты после каждого звука" },
        ["S_Compressor"] = new[] { "Compressor", "Компрессор" },
        ["S_CompressorDesc"] = new[] { "Evens out loudness: quiet speech up, loud peaks down", "Выравнивает громкость: тихая речь громче, пики тише" },
        ["S_Eq"] = new[] { "Equalizer", "Эквалайзер" },
        ["S_EqDesc"] = new[] { "Drag the points: sideways for frequency, up or down for gain. Mouse wheel changes the width, double click resets a point.", "Перетаскивайте точки: в стороны — частота, вверх-вниз — усиление. Колесо мыши меняет ширину, двойной щелчок сбрасывает точку." },
        ["S_EqCustom"] = new[] { "Custom curve", "Своя кривая" },
        ["S_EqVoice"] = new[] { "Voice clarity", "Чёткий голос" },
        ["S_EqWarm"] = new[] { "Warm", "Тёплый" },
        ["S_EqBright"] = new[] { "Bright", "Яркий" },
        ["S_EqBassCut"] = new[] { "Bass cut", "Срез низких" },
        ["S_EqRadio"] = new[] { "Radio", "Радио" },
        ["S_Limiter"] = new[] { "Limiter: {0} dB", "Лимитер: {0} дБ" },
        ["S_LimiterTip"] = new[] { "Nothing leaves louder than this level", "Громче этого уровня звук не проходит" },
        ["S_EqReset"] = new[] { "Reset", "Сбросить" },
        ["S_Glass"] = new[] { "Matte glass window (Windows 11)", "Матовое стекло (Windows 11)" },
        ["S_HighPass"] = new[] { "Rumble filter", "Фильтр гула" },
        ["S_HighPassDesc"] = new[] { "Cuts everything below 80 Hz: bumps, handling noise, wind", "Срезает всё ниже 80 Гц: удары, шорох в руке, ветер" },
        ["S_Gate"] = new[] { "Noise gate", "Шумовой гейт" },
        ["S_GateDesc"] = new[] { "Closes the microphone between sentences", "Закрывает микрофон между фразами" },
        ["S_GateLevel"] = new[] { "Opens above {0} dB", "Открывается от {0} дБ" },
        ["S_AutoGain"] = new[] { "Automatic volume", "Автогромкость" },
        ["S_AutoGainDesc"] = new[] { "Keeps your voice equally loud when you move closer or away", "Держит голос одинаково громким, когда вы ближе или дальше" },
        ["S_DeEsser"] = new[] { "De-esser", "Де-эссер" },
        ["S_DeEsserDesc"] = new[] { "Softens harsh “s” and “sh” sounds", "Смягчает резкие «с» и «ш»" },
        ["S_Reduction"] = new[] { "Holding back", "Сдерживание" },
        ["S_ReductionTip"] = new[] { "How hard the compressor and limiter are working right now (full bar = 20 dB)", "Насколько сильно сейчас работают компрессор и лимитер (полная шкала = 20 дБ)" },
        ["S_Profiles"] = new[] { "Profiles", "Профили" },
        ["S_ProfileCall"] = new[] { "Call", "Звонок" },
        ["S_ProfileRecording"] = new[] { "Recording", "Запись" },
        ["S_ProfileStreaming"] = new[] { "Streaming", "Стрим" },
        ["S_ProfileSave"] = new[] { "Save", "Сохранить" },
        ["S_ProfileSaveTip"] = new[] { "Store all advanced audio settings in the chosen profile", "Сохранить все дополнительные настройки звука в выбранный профиль" },
        ["S_ProfileEmpty"] = new[] { "This profile is empty: set things up, then press Save.", "Этот профиль пуст: настройте звук и нажмите «Сохранить»." },
        ["S_ProfileSaved"] = new[] { "Choosing this profile loads its saved settings.", "При выборе этого профиля загружаются его настройки." },
        ["S_Listen"] = new[] { "Record 5 s and tune by ear", "Записать 5 с и настроить на слух" },
        ["S_ListenTip"] = new[] { "Records five seconds of the microphone and plays them in a loop on this PC, through the settings above. Change them while it plays and hear the difference at once. Press again to stop.", "Записывает пять секунд микрофона и проигрывает их по кругу на этом ПК через настройки выше. Меняйте их во время воспроизведения — разница слышна сразу. Нажмите ещё раз, чтобы остановить." },
        ["S_ListenRecording"] = new[] { "Recording… speak now", "Запись… говорите" },
        ["S_ListenPlaying"] = new[] { "Stop playing", "Остановить" },
        ["S_ListenNoSpeakers"] = new[] { "No speakers or headphones to play the recording on (only the virtual cable).", "Нет динамиков или наушников, чтобы проиграть запись (только виртуальный кабель)." },
        ["S_ListenConnect"] = new[] { "Connect the phone first, then press the button again.", "Сначала подключите телефон, затем нажмите кнопку ещё раз." },
        ["S_PhonePort"] = new[] { "Phone port", "Порт телефона" },
        ["S_PortHint"] = new[] { "Leave at 28282 unless you changed the port in the phone app's advanced settings.", "Оставьте 28282, если не меняли порт в расширенных настройках приложения на телефоне." },
        ["S_ForgetPhone"] = new[] { "Forget all phones", "Забыть все телефоны" },
        ["S_Forgotten"] = new[] { "Pairing removed. The phone will ask to allow this PC next time.", "Сопряжение удалено. В следующий раз телефон снова спросит разрешение." },
        ["S_Looking"] = new[] { "Looking for the phone…", "Поиск телефона…" },
        ["S_Found"] = new[] { "Found {0} at {1}", "Найден {0}: {1}" },
        ["S_NoPhone"] = new[] { "No phone answered. Start PhoneMic on the phone, or type the address it shows.", "Телефон не ответил. Запустите PhoneMic на телефоне или введите адрес, который он показывает." },
        ["S_Connecting"] = new[] { "Connecting…", "Подключение…" },
        ["S_Connected"] = new[] { "Connected — {0} kHz {1}", "Подключено — {0} кГц {1}" },
        ["S_ConnectedMuted"] = new[] { "Connected — muted", "Подключено — микрофон выключен" },
        ["S_PhoneClosed"] = new[] { "The phone closed the connection.", "Телефон закрыл соединение." },
        ["S_Retrying"] = new[] { "Trying again…", "Повторная попытка…" },
        ["S_Declined"] = new[] { "The connection was declined on the phone.", "Подключение отклонено на телефоне." },
        ["S_SelectOutput"] = new[] { "Select a playback device first.", "Сначала выберите устройство воспроизведения." },
        ["S_PortInvalid"] = new[] { "The port must be a number from 1024 to 65535 (default 28282). Check Settings.", "Порт должен быть числом от 1024 до 65535 (по умолчанию 28282). Проверьте настройки." },
        ["S_NotPhoneMic"] = new[] { "That device is not running the current PhoneMic. Update the phone app.", "На этом устройстве не запущена актуальная версия PhoneMic. Обновите приложение на телефоне." },
        ["S_NoPairedBt"] = new[] { "No paired Bluetooth devices. Pair the phone in Windows settings first.", "Нет сопряжённых устройств Bluetooth. Сначала выполните сопряжение в настройках Windows." },
        ["S_BtUnavailable"] = new[] { "Bluetooth is unavailable: {0}", "Bluetooth недоступен: {0}" },
        ["S_NoPhoneFound"] = new[] { "No phone found. Start PhoneMic on the phone (same Wi-Fi network), or type the address it shows.", "Телефон не найден. Запустите PhoneMic на телефоне (та же сеть Wi-Fi) или введите адрес, который он показывает." },
        ["S_AdbMissing"] = new[] { "adb.exe was not found. Install Android SDK Platform-Tools (it comes with Android Studio) or add adb to PATH.", "adb.exe не найден. Установите Android SDK Platform-Tools (входит в Android Studio) или добавьте adb в PATH." },
        ["S_UsbNone"] = new[] { "No phone detected over USB. Check the cable and that USB debugging is turned on.", "Телефон по USB не обнаружен. Проверьте кабель и включена ли отладка по USB." },
        ["S_UsbUnauthorized"] = new[] { "Unlock the phone and tap Allow on the \"Allow USB debugging\" prompt, then try again.", "Разблокируйте телефон, нажмите «Разрешить» в запросе отладки по USB и повторите." },
        ["S_UsbNotStarted"] = new[] { "The phone is connected over USB, but PhoneMic is not started on it. Tap the start button in the phone app.", "Телефон подключён по USB, но PhoneMic на нём не запущен. Нажмите «Старт» в приложении на телефоне." },
        ["S_BtPick"] = new[] { "Pair the phone in Windows Bluetooth settings, press Refresh and select it.", "Выполните сопряжение телефона в настройках Bluetooth, нажмите «Обновить» и выберите его." },
        ["S_BtNotFound"] = new[] { "PhoneMic was not found on that device. Press start in the phone app (with Bluetooth on) and try again.", "PhoneMic на этом устройстве не найден. Нажмите «Старт» в приложении на телефоне (Bluetooth включён) и повторите." },
        ["S_Timeout"] = new[] { "No answer from {0}. Is PhoneMic started on the phone?", "Нет ответа от {0}. PhoneMic запущен на телефоне?" },
        ["S_AllowOnPhoneCode"] = new[] { "Tap Allow on the phone. Allow only if the phone shows this code: {0}", "Нажмите «Разрешить» на телефоне. Разрешайте, только если телефон показывает этот код: {0}" },
        ["S_PhoneOlder"] = new[] { "The phone has an older PhoneMic. Install the same version on both (update the phone app).", "На телефоне более старая версия PhoneMic. Установите одинаковую версию на оба устройства (обновите приложение на телефоне)." },
        ["S_PhoneNewer"] = new[] { "The phone has a newer PhoneMic. Install the same version on both (update PhoneMic on this PC).", "На телефоне более новая версия PhoneMic. Установите одинаковую версию на оба устройства (обновите PhoneMic на этом ПК)." },
        ["S_PhoneProof"] = new[] { "That device could not prove it is your paired phone, so it was not connected.", "Это устройство не подтвердило, что это ваш сопряжённый телефон, поэтому подключение отклонено." },
        ["S_PhoneInCall"] = new[] { "Connected — paused: call on the phone", "Подключено — пауза: на телефоне идёт звонок" },
        ["S_Latency"] = new[] { "Delay or steadiness", "Задержка или стабильность" },
        ["S_LatencyLow"] = new[] { "Low delay", "Низкая задержка" },
        ["S_LatencyBalanced"] = new[] { "Balanced", "Сбалансированно" },
        ["S_LatencySteady"] = new[] { "Steady", "Стабильно" },
        ["S_LatencyHint"] = new[] { "Low delay keeps the least sound waiting, so a busy network is heard as short gaps. Steady waits longer and rides out stalls without a gap. Changes apply at once.", "«Низкая задержка» держит в очереди минимум звука, поэтому на загруженной сети возможны короткие пропуски. «Стабильно» ждёт дольше и переживает подвисания сети без пропусков. Применяется сразу." },
        ["S_PhoneBusy"] = new[] { "The phone is busy with another PC's request, or was asked too often. Try again in a minute.", "Телефон занят запросом другого ПК или его спрашивали слишком часто. Повторите через минуту." },
        ["S_PickNone"] = new[] { "No phone chosen.", "Телефон не выбран." },
        ["S_Phones"] = new[] { "Phones", "Телефоны" },
        ["S_NoPhones"] = new[] { "No phone has connected to this PC yet.", "К этому ПК ещё не подключался ни один телефон." },
        ["S_Overlay"] = new[] { "Mute indicator on top of other windows", "Индикатор микрофона поверх окон" },
        ["S_OverlayDesc"] = new[] { "A small pill showing live or muted, also over games in borderless full screen. Click it to mute or unmute, drag it to move it.", "Небольшая плашка «в эфире» или «выключен», в том числе поверх игр в оконном полноэкранном режиме. Нажмите — выключить или включить микрофон, перетащите — переместить." },
        ["S_OverlayLive"] = new[] { "Mic on", "Микрофон вкл." },
        ["S_OverlayMuted"] = new[] { "Muted", "Выключен" },
        ["S_OverlayHold"] = new[] { "Hold to talk", "Удерживайте, чтобы говорить" },
        ["S_OverlayCall"] = new[] { "Call on the phone", "Звонок на телефоне" },
        ["S_OverlayOff"] = new[] { "Not connected", "Не подключен" },
        ["S_OverlayHide"] = new[] { "Hide", "Скрыть" },
        ["S_UseThisPhone"] = new[] { "Connect to this phone", "Подключиться к этому телефону" },
        ["S_PhonePreferred"] = new[] { "searches look for this one first", "поиск сначала ищет этот" },
        ["S_ForgetThis"] = new[] { "Forget this phone", "Забыть этот телефон" },
        ["S_ForgottenOne"] = new[] { "{0} removed. It will ask to allow this PC next time.", "{0} удалён. В следующий раз он снова спросит разрешение." },
        ["S_LastSeen"] = new[] { "Last connected {0:g}", "Последнее подключение {0:g}" },
        ["S_WinMute"] = new[] { "Follow the Windows microphone mute", "Следовать отключению микрофона в Windows" },
        ["S_WinMuteDesc"] = new[] { "Muting the virtual microphone in Windows (or with a mute key) mutes the phone, and the other way round.", "Отключение виртуального микрофона в Windows (или клавишей) выключает микрофон телефона, и наоборот." },
        ["S_QrButton"] = new[] { "Connect with a QR code", "Подключить по QR-коду" },
        ["S_QrTitle"] = new[] { "Scan with the phone", "Отсканируйте телефоном" },
        ["S_QrHint"] = new[] { "In PhoneMic on the phone open the Wi-Fi tab and tap \"Scan the PC's code\". Works where searching does not. If nothing happens, allow PhoneMic in the Windows firewall.", "В PhoneMic на телефоне откройте вкладку Wi-Fi и нажмите «Сканировать код ПК». Работает там, где поиск не находит телефон. Если ничего не происходит, разрешите PhoneMic в брандмауэре Windows." },
        ["S_QrNoNetwork"] = new[] { "This PC is not on any network.", "Этот ПК не подключён ни к одной сети." },
        ["S_Close"] = new[] { "Close", "Закрыть" },
        ["S_Details"] = new[] { "Connection details", "Подробности соединения" },
        ["S_DetailsIdle"] = new[] { "Not connected.", "Нет подключения." },
        ["S_DetailsWifiDatagrams"] = new[] { "Wi-Fi, sound as datagrams", "Wi-Fi, звук датаграммами" },
        ["S_DetailsWifiConnection"] = new[] { "Wi-Fi, sound on the connection", "Wi-Fi, звук по соединению" },
        ["S_DetailsBody"] = new[] {
            "Connection: {0}\nSound: {1}\nPing {2} ms · total delay {3} ms\nQueue {4:0} ms · margin {5:0} ms · longest wait {6:0} ms\nPackets lost lately: {7} · sound lost (10 s): {8}\nRepaired: {9} patched, {10} in stalls, {11} put back in order, {12} second copies dropped",
            "Соединение: {0}\nЗвук: {1}\nПинг {2} мс · общая задержка {3} мс\nОчередь {4:0} мс · запас {5:0} мс · самое долгое ожидание {6:0} мс\nПотеряно пакетов недавно: {7} · потеряно звука (10 с): {8}\nИсправлено: {9} заполнено, {10} в подвисаниях, {11} возвращено в порядок, {12} лишних копий отброшено" },
        ["S_DetailsSound"] = new[] { "{0} {1} kHz {2}", "{0} {1} кГц {2}" },
        ["S_DetailsBitrate"] = new[] { ", {0} kbps on the phone", ", {0} кбит/с на телефоне" },
        ["S_Mono"] = new[] { "mono", "моно" },
        ["S_Stereo"] = new[] { "stereo", "стерео" },
        ["S_EchoWebRtc"] = new[] { "Use WebRTC's echo canceller", "Использовать эхоподавитель WebRTC" },
        ["S_EchoWebRtcDesc"] = new[] { "Google's AEC3, as in browsers and video calls: removes echo while you talk too. Off: PhoneMic's simpler built-in one.", "AEC3 от Google, как в браузерах и видеозвонках: убирает эхо и когда вы говорите. Выключено — более простой встроенный в PhoneMic." },
        ["S_TrayOpen"] = new[] { "Open PhoneMic", "Открыть PhoneMic" },
        ["S_TrayExit"] = new[] { "Exit", "Выход" },
        ["S_TrayHint"] = new[] { "PhoneMic keeps running here. Right-click the icon to exit.", "PhoneMic продолжает работать здесь. Щёлкните значок правой кнопкой, чтобы выйти." },
    };

    /// <summary>
    /// Switches every text to <paramref name="language"/>: the resources XAML binds to, and what L.T returns
    /// from now on. "Same as Windows" picks Russian for a Russian Windows display language, else English.
    /// </summary>
    /// <param name="resources">The application's resources (App.Current.Resources).</param>
    /// <param name="language">0 = same as Windows, 1 = English, 2 = Russian.</param>
    public static void Apply(ResourceDictionary resources, int language)
    {
        if (language is < 1 or > 2)
        {
            language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
            {
                "ru" => 2,
                _ => 1
            };
        }
        _index = language - 1;
        foreach (var pair in Texts) resources[pair.Key] = pair.Value[_index];
    }

    /// <summary>
    /// The text for <paramref name="key"/> in the current language (the key itself if it does not exist, so a
    /// missing text shows up visibly instead of failing).
    /// </summary>
    public static string T(string key) => Texts.TryGetValue(key, out var values) ? values[_index] : key;

    /// <summary>
    /// The text for <paramref name="key"/> with its {0}, {1}... placeholders filled in.
    /// </summary>
    public static string F(string key, params object[] arguments) => string.Format(T(key), arguments);
}
