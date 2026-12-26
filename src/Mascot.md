# Маскот yt-dlp-ui-manager

Для [исходного логотипа](../42e840ae-6886-4a99-bc42-5757af3a434b.png) встроенный инструмент imagegen подготовил [копию с прозрачным фоном](Mascot.png). Она показана рядом с названием приложения. В [палитре «Оригинальная»](Themes/Original.xaml) для активных вкладок используется `#FE974C`, для основных кнопок — `#FE544F`.

Окно WPF и EXE используют один [значок Windows](App.ico). Все ресурсы встроены в сборку. Для повторной упаковки PNG в ICO из корня проекта понадобится ImageMagick 7.

```powershell
magick src\Mascot.png -define icon:auto-resize=256,128,96,80,72,64,60,56,48,40,36,32,28,24,20,16 src\App.ico
```

## Запрос для встроенного imagegen

```text
Use case: background-extraction. Edit target is image 1, the existing square Windows program mascot logo. Only make the white outer background transparent with clean antialiased edges. Preserve the exact existing mascot at unchanged size, proportions, position, and silhouette, the navy outline, orange hair, orange tail with cream tip, cream face, ears and paws, green download-arrow hairclip, highlights, red play button, and the opaque WHITE triangle inside it. All white INSIDE the silhouette stays fully opaque. Keep the same square frame and close margins and all details of the artwork. No new elements, no shadow or halo, no white sticker border, no changes to the mascot, no lettering. Transparent PNG.
```
