-- PitCrew: laadt het spelstand-script in de game-engine (lua/ge/extensions/pitcrewGame.lua) zodra de
-- mod actief is, en houdt het geladen tot het spel sluit.
extensions.load("pitcrewGame")
setExtensionUnloadMode("pitcrewGame", "manual")
