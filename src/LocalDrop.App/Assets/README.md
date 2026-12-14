# Assety aplikacji Local Drop

Wrzuć tutaj swoje własne grafiki, ikony i logo. Wszystkie pliki obrazów w tym folderze są automatycznie dołączane do zasobów aplikacji podczas budowania (`<Resource Include="Assets\**" />`).

## Obsługiwane nazwy specjalne (wykrywane automatycznie)

- **`app.ico`** — główna ikona pliku `.exe` (`LocalDrop.exe`), okna aplikacji oraz paska zadań Windows.
- **`icon.png`** *(opcjonalnie, jeśli nie ma `app.ico` dla UI)* — ikona wyświetlana w oknie i pasku tytułu.
- **`tray.ico`** lub **`tray.png`** — ikona w zasobniku systemowym (System Tray). Jeśli jej nie podasz, użyta zostanie `app.ico` / `icon.png`.
- **`logo.png`** (lub `logo.jpg`) — logo aplikacji wyświetlane w panelu bocznym / nagłówku programu.

## Własne arty i grafiki
Możesz tu również wrzucić dowolne inne pliki graficzne (`.png`, `.jpg`, `.ico`, `.webp`).
Jeśli na razie nie dodasz własnych plików, aplikacja użyje wbudowanej ikony zastępczej, więc projekt zawsze skompiluje się poprawnie.
