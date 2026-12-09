# PaintBooth BeamNG-exportproef

`dotnet run --project tools/linux-paintbooth-bng-test/linux-paintbooth-bng-test.csproj -c Debug`

De proef gebruikt alleen een tijdelijke, synthetische spel- en gebruikersmap en start geen game. Zij controleert ongeldige invoer, botsingen met bestaande bestanden, bestaande PaintBooth-archieven, symlinks, een geïnjecteerde schrijffout en gelijktijdige exports in één proces. Via een echte helper op een willekeurige loopbackpoort test zij ook een geaccepteerde en een geblokkeerde origin. De tests veranderen geen echte spelmappen.

Een bestaande zip mag alleen worden vervangen als de entrynamen en het jbeam overeenkomen met een eerdere export. Omdat bestanden binnen die zip toch bewerkt kunnen zijn, blijft bij iedere vervanging de volledige vorige zip als `.paintbooth-backup-*.zip.bak` bewaard; die laadt de game niet als mod en de gebruiker kan hem handmatig herstellen. Een andere toepassing kan bestanden nog wijzigen tussen controles en de rename; dit is geen bewijs tegen gelijktijdig actieve software met dezelfde gebruikersrechten. De praktijk met een draaiende game, crash/stroomverlies en Windows-bestandssystemen is niet getest.
