# PaintBooth AC-exportproef

`dotnet run --project tools/linux-paintbooth-ac-test/linux-paintbooth-ac-test.csproj -c Debug`

De proef maakt uitsluitend tijdelijke, synthetische AC-mappen en verwijdert die na afloop. In Debug kunnen controlepunten fouten tijdens voorbereiden en omschakelen injecteren. De proef controleert ook dat bij een mislukte rollback de oorspronkelijke map als `.pitcrew-backup-*` bewaard blijft. In Release is deze foutinjectie niet beschikbaar.

De omschakeling bestaat uit twee directory-renames. Bij een procescrash of stroomuitval daartussen kan de oorspronkelijke skin onder die backupnaam staan en de nieuwe onder `.pitcrew-stage-*`; automatisch crashherstel is nog niet geïmplementeerd. Een gelijktijdig ander proces dat dezelfde bestanden wijzigt kan de controle en kopie doorkruisen. Een achtergebleven backup mag niet automatisch worden gewist voordat vaststaat welke versie de gebruiker wil behouden.
