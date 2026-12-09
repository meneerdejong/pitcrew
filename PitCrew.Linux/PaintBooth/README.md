# Linux PaintBooth-demo

Deze component is een **oningelogde demo** met de meegeleverde voorbeeldauto. `PaintBoothDemoView` kan als Avalonia-dashboardinhoud worden gebruikt; `PaintBoothDemoWindow` toont dezelfde view in een los venster. De shell moet de view bij definitief verwijderen `Dispose()`-en. De dashboardpagina blijft bij tabwissels gekoppeld maar verborgen, zodat het schilderwerk in die appsessie behouden blijft. Bij definitief sluiten of werkelijk losmaken en opnieuw koppelen start de demo opnieuw. De shell toont de view op de eigen PaintBooth-pagina (`MainWindow.PaintBoothDemo.cs`); de pagina maakt WebKit pas bij het eerste bezoek aan.

De meegeleverde voorbeeldauto is de Alpine A110 GT4 Evo uit Automobilista 2, om te laten zien en te beschilderen (besluit eigenaar, 9 december 2026: modellen staan erin om te tonen, niet om te downloaden; exporteren of installeren gaat alleen met de eigen gamebestanden van de speler). De bundel wordt sinds 9 december gebouwd uit `tools/PaintBoothHelper/source`. `tools/PaintBoothHelper/tools/make-demo-car.mjs` kan een eenvoudige vervangauto maken, maar wordt niet gebruikt.

De read-only demoserver serveert alleen de ingebedde `web/`-bestanden op een eigen willekeurige loopbackpoort. Hij heeft geen helperroutes en de CSP laat alleen verbindingen met die eigen origin toe. Via de native WebKit-navigatieguard zijn andere navigaties en nieuwe vensters geblokkeerd. Om poortovername tijdens asynchrone GTK-afsluiting te voorkomen blijft één server voor het gehele proces actief, ook na sluiting van de laatste view; de listener wordt tijdens procesafsluiting gesloten. Browserdata zijn ephemeraal. Er is geen accounttoken of bevoegde berichtbrug. Een aanvullende beheerder met dezelfde gebruikersrechten als het proces blijft buiten de bewezen grens.

De animatieframes van de demo worden gepauzeerd terwijl de pagina of dashboardlade verborgen is, of het hoofdvenster is geminimaliseerd. Bij terugkeer worden ze hervat zonder het ontwerp opnieuw te laden. De framebewaking wordt uitsluitend in de eigen demo-origin toegepast; zij regelt geen account- of gamebestanden.

De functies voor verbinden met een lokale gamehelper, inloggen en galerie worden in de demo verborgen. Daardoor zijn eigen gamebestanden, installatie/export naar een spel, delen en galerie niet beschikbaar. De meegeleverde Painter kan in zijn standaardstatus nog verwijzen naar een helper; de shell moet de gebruiker daarom duidelijk maken dat dit de demo is. De gebruikerservaring is niet op een echte desktop gevalideerd; het pakket vraagt `libwebkit2gtk-4.1-0` in `dependencies.txt` en bij `install-user.sh`, omdat een tar.gz zelf geen systeempakketten kan vereisen. VR-overlay, VR-invoer en capture zijn niet geïmplementeerd in deze component.

Het PaintBooth-tabblad biedt daarnaast expliciet **Openen in browser**. Deze actie start de bestaande afzonderlijke lokale PaintBooth-helper en opent de volledige schilder in de gewone browser, die eigen gamebestanden en export ondersteunt. Dit is een aparte browser- en helpersessie, geen accountbrug naar de ingebedde demo; de gebruiker logt daar zo nodig zelf in. De verbinding met echte Linux-gamebestanden en de browserinteractie zijn nog niet als volledige praktijkrit gevalideerd.

Een BeamNG-export wordt eerst volledig als nieuwe tijdelijke zip in de mods-map voorbereid en pas daarna op de doelnaam gezet. Een bestaande zip wordt alleen vervangen als entrynamen en jbeam overeenkomen met een eerdere PaintBooth-export; een vreemd archief of archief met extra bestanden vraagt een andere skinnaam. Omdat iemand bestaande bestanden binnen de zip kan hebben gewijzigd, blijft bij vervanging de vorige zip als `.paintbooth-backup-*.zip.bak` bewaard. De controle beveiligt niet tegen een andere toepassing die exact tegelijk dezelfde bestanden verandert. De test met synthetische mappen staat in `tools/linux-paintbooth-bng-test/`; een echte BeamNG-export is hiermee nog niet aangetoond.

## Systeemafhankelijkheden

Op een schone Ubuntu 26.04-installatie is de native runtime `libwebkit2gtk-4.1-0` nodig naast de normale Avalonia/.NET-appvereisten. Ubuntu's pakketafhankelijkheden leveren onder meer GTK3, JavaScriptCoreGTK, GStreamer, bubblewrap en xdg-dbus-proxy. De NuGet-verwijzing bundelt WebKitGTK niet. Een werkende grafische stack met WebGL2 is nodig voor de 3D-auto. De component controleert bij constructie of `libwebkit2gtk-4.1.so.0` kan worden geladen en gooit anders `PlatformNotSupportedException`; de shell moet dat afvangen en een gelokaliseerde melding tonen. Distributie en versies buiten de geteste Ubuntu-installatie moeten nog worden gecontroleerd.

## Lokale rooktest

```sh
dotnet build tools/linux-paintbooth-test/LinuxPaintBoothSmoke.csproj -c Debug
dotnet tools/linux-paintbooth-test/bin/Debug/net10.0/LinuxPaintBoothSmoke.dll wayland
dotnet tools/linux-paintbooth-test/bin/Debug/net10.0/LinuxPaintBoothSmoke.dll x11
```

De test vereist een actieve desktop. Hij gebruikt een eigen tijdelijke server, de echte demoassets en geen accountgegevens. Als poort 4590 vrij is, bindt hij daarop tijdelijk een nephelper om te bewijzen dat de Painter hem niet kan bereiken; als de poort al bezet is wordt die specifieke controle overgeslagen. Geen echte helper wordt benaderd. De proef controleert ook blokkering van vreemde origins, losmaken/opnieuw koppelen en het opruimen bij twee geforceerde fouten in native signaalregistratie. De geïsoleerde tests zijn geen bewijs voor alle popup-, download-, WebRTC-, DNS- of lokale-procesaanvallen, noch voor prestaties of VR-hardware. Ze dienen te worden herhaald bij upgrades van Avalonia of WebKitGTK.
