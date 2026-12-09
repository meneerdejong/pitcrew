# Grip: Jack en Carlo

Controles voor de grip uit de eigen versnellingen van de auto (26 oktober 2026), zonder database en zonder spel:

- **Jack** (`CornerMeasure`, `CornerDiagnosis`): de grip-metingen per doorkomst (hardste remmen, de dip tussen remmen en
  insturen, dwarskracht en straal in de top, grip op de uitgang) op nagebootste bochten, en wat Jack ervan maakt:
  grip over in de top, uitrollen voor het insturen, grip onbenut op de uitgang, een krappere lijn bij dezelfde grip.
  De grip-uitleg komt direct na de fout die hij verklaart.
- **Carlo** (`GripEnvelope`): een stint tegen de stint voor zijn laatste setupadvies, met de ruis van ronde tot ronde
  erbij. Alleen een verschil dat groter is dan die ruis telt; "geen verschil" alleen als de stints rustig genoeg zijn.
- **Per wiel** (`GripChannels`, `TyreGripStats`): de regel "GripChannels" in sync.log (wat een spel geeft aan sliphoek,
  belasting en camber, en hoe groot) en Carlo's camber op het belaste wiel en sliphoek per as in zijn stintlog.

```powershell
dotnet run --project tools/grip-test/GripTest -c Debug
```

Op echte opnames: `corner-coach-sim <sessie> --grip` geeft per bocht hoe elke meting met de bochttijd samenhangt en
hoeveel hij van ronde tot ronde beweegt; `carlo-sim <sessie> --all` logt Carlo's vergelijking ("Carlo: grip tegen stint").
