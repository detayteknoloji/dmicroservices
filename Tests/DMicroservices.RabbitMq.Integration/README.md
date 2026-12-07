# RabbitMQ testlerinin kullanımı

RabbitMQ tarafı için iki test projesi vardır. İkisi de doğrudan DMicroservices kaynak kodunu referans alır.

| Proje | Broker gerekir mi | Nasıl çalışır |
|---|---|---|
| `Tests/DMicroservices.RabbitMq.UnitTests` | Hayır | `dotnet test`; sahte kanal ve bağlantı nesneleri kullanır |
| `Tests/DMicroservices.RabbitMq.Integration` | Evet | `Run-RabbitMqIntegration.ps1`; geçici bir RabbitMQ'yu Docker ile kurar |

## Unit testler (broker gerekmez)

Repository'nin ana klasöründe, lokalde .NET 5 runtime ile:

```powershell
dotnet test Tests/DMicroservices.RabbitMq.UnitTests -p:GeneratePackageOnBuild=false
```

108 test, yaklaşık 6 dakika. Yeniden başlatma ve durdurma testleri kütüphanenin kendi beklemelerini (kapatma 10 sn ve 3 sn, `StopConsume` 15 sn) beklediği için yavaştır. Testler `RABBITMQ_URI` ortam değişkenini temizler; hiçbir broker'a bağlanmaz.

- `AckChannelTests`: `BasicAck` yardımcısının ve kütüphanenin `BasicNack`'inin mesajı teslim eden kanala gitmesi; kanal değişince ack'in atlanması; `async void` callback, callback'ten başlatılan task, `multiple: true`, callback dışından ack, eski ve yeni kanalda aynı tag; handler ack attıktan sonra exception fırlattığında ve otomatik ack'li consumer'da nack atılmaması; aynı mesaja ikinci ack'in atılmaması; nack'lenmiş mesaja ack atılmaması; aynı anda gelen ack'lerden yalnız birinin gitmesi; uzun ömürlü işçinin yeni kanaldaki aynı numaralı mesajı yeni kanala ack'lemesi.
- `PublishConnectionTests`: `RabbitMqPublisher<T>`'nin 15 metodunun kanalı publish bağlantısından açması; kanal açılamadığında 3 deneme; mesaj yazıldıktan sonraki hatanın tekrar denenmemesi.
- `ConsumerRestartTests`: kanal kapanışında tek kapatma ve tek yeniden başlatma (aynı anda iki sinyal, kapatması yapılmış consumer'dan geç gelen sinyal, `BasicRawConsumer`'ın kendini zincirleme tetiklememesi).
- `ConsumerStopTests`: `StopConsume`'un önce broker'da iptal edip sonra kanalı kapatması ve kendi sinyalleriyle yeniden başlamaması; otomatik ack'li consumer'ın durdurma beklerken teslim edilmiş mesajı işlemesi; yeniden bağlanma döngüsündeyken durdurulan consumer'ın kendiliğinden başlamaması; `ChangePrefetchCount` sonrası eski kanalın kapanması ve consumer'ın yeniden bağlanabilmesi; kapatma döngüsünün bu arada başlatılan consumer'a dokunmaması; açık kalmış kanalın yenisi açılmadan kapatılması.
- `QueueChannelTests`: kuyruk sorgulanıp yoksa oluşturulurken hata olursa açılan kanalların kapatılması (pasif sorgu hata verirse ilk kanal, kuyruk oluşturma da hata verirse ikinci kanal); exchange kanalında tanımlama hata verirse kanalın kapatılması.
- `ConnectionCloseTests`: `CloseConnections`'ın consumer ve publish bağlantılarını kapatması.
- `InFlightDeliveryTests`: iki mesajın aynı consumer nesnesinde aynı anda işlenmemesi; kapanmış kanalın tesliminin handler'a verilmemesi (otomatik ack hariç), kapanan kanalın çalışan callback'i dönmeden consumer'ın yeniden başlamaması, bekleme uzayınca `ConsumerAlertNotifier`'ın çağrılması.

## Entegrasyon testleri (Docker ile)

PowerShell (Windows PowerShell 5.1 ya da PowerShell 7), çalışan Docker Desktop ve bilgisayarınızda .NET SDK gerekir. Repository'nin ana klasöründe:

```powershell
dotnet restore Tests/DMicroservices.RabbitMq.Integration
powershell -File Tests/DMicroservices.RabbitMq.Integration/Run-RabbitMqIntegration.ps1
```

Script projeyi Release olarak build eder, Docker Compose ile geçici bir RabbitMQ başlatır ve test uygulamasını Linux .NET 5 container'ında çalıştırır. Tamamı yaklaşık 15 dakika sürer.

Docker'da şu image'lar önceden bulunmalıdır:

- `rabbitmq:3-management-alpine`
- `mcr.microsoft.com/dotnet/aspnet:5.0`

Script image indirmez. Her çalıştırmada benzersiz bir Compose proje adı ve private Docker network oluşturur. Host'a port açmaz; fixture için ayrı test kullanıcısı kullanır. Testler bittikten sonra veya hata oluştuğunda `finally` içinde o çalışmaya ait container'ları, network'ü ve anonymous volume'ları temizler.

Senaryolar beş grupta koşar. Yalnızca bazılarını çalıştırmak için `-Group`, projeyi daha önce Release olarak build ettiyseniz `-NoBuild` kullanılabilir:

```powershell
powershell -File Tests/DMicroservices.RabbitMq.Integration/Run-RabbitMqIntegration.ps1 -Group main,raw -NoBuild
```

Tek tek senaryo koşturmak için `-Scenarios` kullanılabilir (S5 için `-Group restart` gerekir):

```powershell
powershell -File Tests/DMicroservices.RabbitMq.Integration/Run-RabbitMqIntegration.ps1 -Scenarios S7 -NoBuild
```

| Grup | Senaryo | Ne doğrulanır |
|---|---|---|
| `main` | S1 | 20 mesaj birer kez işlenir; uygulamanın broker'da iki bağlantısı vardır: `<HOSTNAME>` ve `<HOSTNAME>-publish` |
| `main` | S2 | İlk kanal, callback'i çalışırken ve prefetch ile alınmış mesajlar istemcide sıradayken bir hatayla kapanır. Callback dönene kadar consumer yeniden başlamaz, sıradaki mesajlar handler'a verilmez; yeni kanal `unknown delivery tag` ile kapanmaz, yeniden teslim edilen mesajlar bir kez işlenir |
| `main` | S3 | Consumer bağlantısının okuma döngüsü 12 sn bloke edilir; o sırada publish gecikmez. Bloke bitince gelen kapanış sinyali ikinci bir kapatma başlatmaz, kuyrukta tek consumer kalır |
| `main` | S4 | Publish bağlantısı broker tarafından kapatılır; ardından yapılan publish'ler başarılıdır ve tek publish bağlantısı kalır |
| `main` | S7 | Handler mesajı ack'ledikten sonra exception fırlatır; ayrıca otomatik ack'li consumer'ın handler'ı exception fırlatır. İki durumda da kanal kapanmaz (kütüphane ack'lenmiş mesaja nack atarsa broker kanalı `406 unknown delivery tag` ile kapatır) |
| `guard` | S6 | Kanal, callback'i çalışırken kapanır ve callback 16 sn sürer (3 tekrar); her tekrarda kuyrukta tek consumer kalır ve yeniden teslim edilen mesaj eski callback bitmeden işlenmez |
| `raw` | S2R | S2'nin `BasicRawConsumer` ile aynısı; consumer yeni kanalda dinlemeye döner |
| `stop` | S8 | Consumer `StopConsume` ile durdurulur ve durdurma beklerken kuyruğa mesaj yazılır. Consumer kendiliğinden yeniden başlamaz; mesajlar durdurulan consumer'a teslim edilmez (yeniden başlatınca `redelivered` gelmez); `StartConsume` ile başlatılan consumer kanalı kapanınca yeniden bağlanır |
| `stop` | S8R | S8'in `BasicRawConsumer` ile aynısı |
| `stop` | S9 | `ChangePrefetchCount` iki kez çağrılır; kuyrukta tek consumer kalır, sonrasında kanal kapanınca consumer yeniden bağlanır |
| `stop` | S10 | Exchange consumer'ının bağlaması istemci tarafında hata verir ve consumer 10 sn'de bir yeniden dener; consumer bağlantısında kanal birikmez. Bu döngüdeyken durdurulan consumer, hata nedeni kaldırılınca kendiliğinden başlamaz |
| `stop` | S11 | Consumer'lar durdurulduktan sonra `CloseConnections` çağrılır; consumer ve publish bağlantıları kapanır ve geri gelmez, sonraki publish yeni bağlantı açar |
| `restart` | S5 | Broker 30 sn durdurulup yeniden başlatılır; publish'ler üçer denemeden sonra `false` döner, broker dönünce publish ve consumer kendiliğinden düzelir, başarılı publish'ler kaybolmaz |

Test uygulaması her denetim için `RESULT PASS` ya da `RESULT FAIL` satırı yazar; script sonunda grup bazında özet verir ve başarısız grup varsa hata fırlatır.

Uygulama `RABBITMQ_TEST_ENABLE=1` verilmeden çalışmaz. Senaryolar kanal ve bağlantı kapatır, S5 broker'ın durdurulmasını bekler; bu nedenle yalnızca geçici test broker'ına karşı çalıştırın. Script gerekli ayarları kendi fixture'ı için otomatik verir.

S2 ve S3, istemcinin okuma döngüsünü `ModelShutdown` olayına eklenen bir işleyiciyle oyalar: S2'de 1,5 sn (eski ack'lerin yeni kanala ulaştığı dalı her koşuda oluşturmak için), S3'te 12 sn (bağlantının takılmasını oluşturmak için). S6'da oyalama yoktur.

## Son doğrulama ve kapsam sınırı

Unit testler Windows .NET **5.0.17** üzerinde **108/108** başarılı.

Entegrasyon senaryoları DMicroservices **3.1.116.1** ve **3.1.120** kaynaklarının ikisinde de, Linux .NET **5.0.17**, RabbitMQ **3.13.7** ve RabbitMQ.Client **6.2.1** ile Docker fixture içinde, script Windows PowerShell **5.1** ile çalıştırılarak başarılı: `main` **15/15**, `guard` **3/3**, `raw` **5/5**, `stop` **13/13**, `restart` **5/5**.

Aynı senaryolar düzeltmelerden önceki kaynakta şu sonuçları vermişti: S2'de yeni kanal `unknown delivery tag 1` ile kapandı; S3'te ilk publish 11,5 sn bekledi; ayrı publish bağlantısı yoktu; S2R'de consumer geri gelmedi; S7'nin iki durumunda da kanal her mesajda `406 PRECONDITION_FAILED - unknown delivery tag 1` ile kapandı.

`stop` grubunun senaryoları düzeltmelerden önceki kaynakta 11 denetimden 7'sinde başarısız oldu: S8 ve S8R'de durdurma beklerken yazılan 5 mesajın 5'i de durdurulan consumer'a teslim edilip yeniden başlatınca `redelivered` olarak geldi, durdurulup başlatılan consumer kanalı kapanınca geri bağlanmadı; S9'da ikinci `ChangePrefetchCount` çağrısı consumer'ı durdurmadan döndü ve kuyrukta iki consumer kaldı; S10'da consumer bağlantısındaki kanal sayısı 2'den 13'e çıktı ve yeniden deneme döngüsündeyken durdurulan consumer, hata nedeni kalkınca kendiliğinden başladı. S11 önceki kaynakta derlenmez (`CloseConnections` yoktur).

Kütüphaneyi kullanan uygulamalara özel consumer'lar ve iş akışları bu projenin kapsamında değildir. Ack'in callback akışı dışından ya da callback'in kendi mesajından başka bir tag ile atıldığı durumlarda kütüphane eski davranışı (güncel kanal) korur; bu durumlar için senaryo yoktur.
