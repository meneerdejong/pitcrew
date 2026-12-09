# Track limits: opslag, replay en offscreen UI

Een Windows-consoletool voor de echte SessionRecorder → LocalTelemetryStore →
RecordedSessionReader-keten. Iedere run maakt een nieuwe, unieke map onder
%TEMP%\PitCrewTrackLimitsTest. De tool opent geen gebruikersdatabase en start geen
PitCrew-app of spel. Wegwerpdatabases en results.json blijven daar voor inspectie;
geen testgegevens horen in Git.

Vanuit App:

    dotnet run --project tools\track-limits-test\TrackLimitsTest\TrackLimitsTest.csproj -c Debug

De controles behandelen:

- Optionele scalarvelden, false, nul en null, bronidentiteit en bronklok.
- Vier wielobservaties, inclusief alle vectoren, materiaal-ID's en bronkanalen.
- Mutatie na opnemen verandert de opgeslagen snapshot niet.
- Native TyresOut=4 blijft behouden zonder CSP-observatie.
- Niet-finiete optionele data verhinderen het bewaren van de basisframe niet.
- Corrupte, verkeerde en overlopende optionele JSON wordt onbekend;
  de basisframe blijft leesbaar.
- Een database zonder de nieuwe kolommen is vóór en na de echte automatische
  schemamigratie leesbaar. Oude rijen blijven TyresOut=-1, TrackLimits=null.
- De AC-rondestatushelper houdt een waargenomen ongeldige ronde vast bij vroeg
  gewiste geldigheid of wegvallende CSP-data, zonder oude data naar een nieuwe
  native ronde mee te nemen. Een last-lapverdict wordt alleen op een waargenomen
  +1-overgang met overeenkomende bronrondeteller gekoppeld; late/sprong/reset-
  associaties blijven onbekend.
- Drie volledige synthetische rondes lopen door de echte recorder: ontbrekend
  eindbewijs en expliciet ongeldig leveren geen schone/beste ronde op, terwijl
  overeenkomend positief eindbewijs dat wel kan. Dit is een softwarecontracttest,
  geen bewijs dat spelvelden atomair of oorzakelijk dezelfde grens beschrijven.
- Joined-known/previous-lapmetadata blijven bij opslag en replay false/null.
- Een lokale DebugRecorder houdt header, events, eerste en gethrottelde
  telemetrieframe en footer buiten de uploadbuffer; er is geen API-client/netwerk.

## Renderen zonder zichtbaar venster

    dotnet run --project tools\track-limits-test\TrackLimitsTest\TrackLimitsTest.csproj -c Debug -- --render

TrackLimitsWindow.cs wordt rechtstreeks uit de appbron gelinkt. De tool
construeert uitsluitend dat venster met synthetische data en rendert de content
naar track-limits-window.png, zonder Show() of ShowDialog(). Een dispatcher-/
layoutpass maakt de DataGrid-kolommen correct op breedte. De PNG toont een
vergrote clientviewport van 1050×1250 pixels zonder titelbalk. Dit is geen
screenshot van een actieve spelverbinding. De test controleert ook dat een
ongeldige ronde als “Nee” verschijnt en een ontbrekende schaal als “Onbekend”.

De MainWindow-koppeling is alleen gereviewd: replay-enrichment moet vóór actuele
CSP-/geometrieaanroepen terugkeren. Het venster mag dan geen actuele live
geometrie-status naast opgeslagen replaydata plaatsen. De tool construeert geen
volledige MainWindow en claimt geen runtime-replayintegratietest.

## Alleen expliciet: bestaande integraties voorbereiden

Normale tests schrijven uitsluitend in hun eigen tijdelijke map en doen geen
downloads. Alleen deze expliciete vlag activeert bestaande installatie-API's:

    dotnet run --project tools\track-limits-test\TrackLimitsTest\TrackLimitsTest.csproj -c Debug -- --prepare-integrations

Dit pad controleert eerst alleen-lezen dat AC, AMS2 en BeamNG niet draaien en
weigert anders iedere voorbereidingsactie. Het start of sluit geen processen.
Daarna gebruikt het bestaande AssettoCorsaIntegration.Install() en
BeamNGIntegration.Install() voor niet-geïnstalleerde/verouderde integraties.
Die API's vervangen uitsluitend PitCrew's eigen appbestanden/modzip via hun
bestaande tijdelijke bestanden en rename; spelinstellingen blijven staan.

Als AMS2 geïnstalleerd is en PakKeys.Ready onwaar is, gebruikt de tool
PakKeys.DownloadAsync om de bestaande PCarsTools-sleuteltabel voor gamearchieven
voor te bereiden. Hij print geen sleutels of broncode, alleen de uitslag en
bestandsnamen. Een bestaande cache wordt niet gedownload of gewijzigd.
De tool bevat geen eigen installatielogica of alternatieve configuratie.

De vlag is tijdens ontwikkeling op Megatron niet uitgevoerd. Uitvoering op
Station en een echte live spelverbinding controleert de hoofdtaak afzonderlijk.
