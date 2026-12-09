# Generates Strings.resx (English, neutral) and Strings.ru.resx from one table.
# The table is the single source of truth: edit it, run the script, commit all three files.
# Usage (from the repository root):
#   python3 src/ExtDrive.App/Localization/generate_strings.py
# Each row: (key, English, Russian). Keys: <Area>_<Name>; {0}, {1}... are string.Format arguments
# and must be the same in every language (LocalizationTests checks it).
import os
import sys
from xml.sax.saxutils import escape

S = [
("App_Title", "ExtDrive", "ExtDrive"),
("Cancel", "Cancel", "Отмена"),
("Error_Title", "Error", "Ошибка"),

("Nav_Home", "Home", "Главная"),
("Nav_Settings", "Settings", "Настройки"),

("Home_Header", "Home", "Главная"),
("Home_CardTitle", "Sample page", "Пример страницы"),
("Home_CardText", "Replace this page with the real content of ExtDrive.", "Замените эту страницу настоящим содержимым ExtDrive."),
("Home_Clicks", "Button clicked {0} times", "Кнопка нажата {0} раз"),
("Home_Click", "Click", "Нажать"),
("Home_Reset", "Reset", "Сбросить"),
("Home_ResetTitle", "Reset the counter?", "Сбросить счётчик?"),
("Home_ResetMessage", "The counter will start from zero again.", "Счётчик снова начнётся с нуля."),

("Unit_B", "B", "Б"),
("Unit_KB", "KB", "КБ"),
("Unit_MB", "MB", "МБ"),
("Unit_GB", "GB", "ГБ"),
("Unit_TB", "TB", "ТБ"),

("Settings_Header", "Settings", "Настройки"),
("Settings_Appearance", "Appearance", "Оформление"),
("Settings_Theme", "Theme", "Тема"),
("Settings_ThemeDescription", "\"System\" follows the Windows setting", "«Системная» следует настройке Windows"),
("Theme_System", "System", "Системная"),
("Theme_Light", "Light", "Светлая"),
("Theme_Dark", "Dark", "Тёмная"),
("Settings_Language", "Language", "Язык"),
("Settings_LanguageDescription", "\"System\" uses the Windows display language", "«Системный» использует язык интерфейса Windows"),
("Language_System", "System", "Системный"),
("Language_English", "English", "English"),
("Language_Russian", "Русский", "Русский"),
("Settings_About", "About", "О программе"),
("Settings_Version", "Version {0} · .NET {1}", "Версия {0} · .NET {1}"),
("Update_Section", "Updates", "Обновления"),
("Update_Title", "ExtDrive updates", "Обновления ExtDrive"),
("Update_Check", "Check for updates", "Проверить обновления"),
("Update_Checking", "Checking GitHub for a new version…", "Поиск новой версии на GitHub…"),
("Update_UpToDate", "You have the latest version ({0}).", "Установлена последняя версия ({0})."),
("Update_Available", "Version {0} is available ({1}).", "Доступна версия {0} ({1})."),
("Update_AvailableNoAsset", "Version {0} is available, but it has no \"{1}\" file for this build. Open the release page to choose a file.", "Доступна версия {0}, но в ней нет файла «{1}» для этой сборки. Откройте страницу релиза, чтобы выбрать файл."),
("Update_Prerelease", "pre-release", "предварительная"),
("Update_CheckFailed", "Could not check for updates: {0}", "Не удалось проверить обновления: {0}"),
("Update_Download", "Download", "Скачать"),
("Update_Downloading", "Downloading {0}…", "Загрузка {0}…"),
("Update_DownloadingProgress", "Downloading {0}: {1} of {2}", "Загрузка {0}: {1} из {2}"),
("Update_DownloadFailed", "Could not download the update: {0}", "Не удалось скачать обновление: {0}"),
("Update_Cancelled", "Cancelled.", "Отменено."),
("Update_DownloadedInstaller", "The installer is downloaded and its SHA-256 checked: {0}", "Установщик скачан, SHA-256 проверена: {0}"),
("Update_DownloadedArchive", "The archive is downloaded and its SHA-256 checked: {0}\nClose ExtDrive and unpack the archive over the current copy.", "Архив скачан, SHA-256 проверена: {0}\nЗакройте ExtDrive и распакуйте архив поверх текущей копии."),
("Update_Install", "Install", "Установить"),
("Update_InstallConfirmTitle", "Install the update?", "Установить обновление?"),
("Update_InstallConfirmMessage", "ExtDrive will close and the installer of the new version will start.", "ExtDrive закроется, и запустится установщик новой версии."),
("Update_ShowInFolder", "Show in folder", "Показать в папке"),
("Update_ReleaseNotes", "What's new", "Что нового"),
("Update_CheckAutomatically", "Check for updates at startup", "Проверять обновления при запуске"),
("Update_CheckAutomaticallyDescription", "At most once a day ExtDrive asks GitHub whether a new release is out. Nothing is downloaded without your consent.", "Не чаще раза в сутки ExtDrive спрашивает у GitHub, вышел ли новый релиз. Без вашего согласия ничего не скачивается."),
("Update_IncludePrereleases", "Offer pre-release versions", "Предлагать предварительные версии"),
("Update_IncludePrereleasesDescription", "Also offer releases marked on GitHub as pre-release. They may be less stable.", "Предлагать и релизы, отмеченные на GitHub как предварительные. Они могут быть менее стабильны."),
("Settings_AboutText", "A Windows desktop application.", "Настольное приложение для Windows."),
]

def resx(lang_index):
    out = ['<?xml version="1.0" encoding="utf-8"?>', '<root>',
           '  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>',
           '  <resheader name="version"><value>2.0</value></resheader>',
           '  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>',
           '  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>']
    keys = set()
    for row in S:
        key = row[0]
        assert key not in keys, "duplicate key " + key
        assert len(row) == 3, "row needs (key, en, ru): " + key
        keys.add(key)
        out.append(f'  <data name="{key}" xml:space="preserve"><value>{escape(row[lang_index])}</value></data>')
    out.append('</root>')
    return "\n".join(out) + "\n"

d = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__))
for name, index in (("Strings.resx", 1), ("Strings.ru.resx", 2)):
    with open(os.path.join(d, name), "w", encoding="utf-8", newline="\n") as f:
        f.write(resx(index))
print(len(S), "strings")
