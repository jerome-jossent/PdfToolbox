# PDF Toolbox — version WinUI 3 (C# / .NET 8 / Windows App SDK 2.6.5)

Prérequis : Windows 10 (1809+) ou 11, Visual Studio 2022 avec la charge de travail
« Développement .NET Desktop » (composants Windows App SDK C# / modèles WinUI), accès Internet au premier build (NuGet).

1. Ouvrir PdfToolbox.sln
2. Configuration : Debug | x64
3. F5 (ou Ctrl+F5)

Application non empaquetée (pas de MSIX), runtime embarqué : aucun runtime à installer.
Publication : clic droit sur le projet > Publier, ou
    dotnet publish -c Release -r win-x64

Icônes PNG : dossier Assets/ (copiées à côté de l'exe).
Impression : interface d'impression Windows (PrintManager / PrintDocument), aperçu fourni par l'application.

Texte : sélection à la souris + Ctrl+C (bibliothèque PdfPig, Apache 2.0). F11 : plein écran. Clic molette maintenu : déplacer la fenêtre.
