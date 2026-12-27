# Rentient → Günlük Kasa

Yerel geliştirme sürümü. Bütün kanallar varsayılan olarak kapalıdır. Canlı yayın ve gerçek veri aktarımı için Burak'ın ayrıca onayı gerekir. Bu belgede gerçek işletme kimliği, parola ve etkin başlangıç tarihi yoktur.

## Kapsam ve kayıt sahipliği

- Rentient tarafında yalnızca `bkkbike.com` eşlemesiyle doğrulanan, aktif ve demo olmayan tek işletmenin seçili `Asia/Bangkok` şubesi gönderim yapabilir. Günlük Kasa aynı iki kimliği ayrıca doğrular.
- `DailyCashInterceptor` yeni müşteri ödemesini kendi veritabanı işlemi içinde `DailyCashOutbox` tablosuna bağlar. Quartz işçisi (`DailyCashJob`) iki saniyede bir çalışır. Ödeme kaydı HTTP yanıtı beklemez. Dakikalık tarama başlangıçtan itibaren kuyrukta eksik kaynakları tamamlar.
- İmzalı `POST /api/integrations/rentient/v1/events` çağrısında HMAC-SHA256 girdisi `rentient.dailycash.v1.{unixSeconds}.` ve gövdenin değişmemiş UTF-8 baytlarıdır. En fazla 5 dakika saat farkı ve 32 KiB gövde kabul edilir. Çerez tek başına yetki vermez. Gönderim hedefi sabit HTTPS adresidir, yönlendirme izlenmez.
- Kasa aynı SQLite işlemi içinde kaydı, kaynak bağlantısını ve alındı belgesini yazar. `RentientReceipts` kaynak başına gövdeyi ve SHA-256 özetini saklar. Aynı anahtar ve gövde ikinci kayıt üretmez. Farklı gövde incelemeye düşer. Bu tablolarda plaka ve açıklama bulunabilir. Erişimi ve yedekleri kasa verileriyle aynı kapsamda koruyun.
- `RentientLines` ve `RentientFleets` sadece aktarılan kayıtların sahipliğini belirtir. Önceden var olan satırlar sahiplenilmez. Aynı gün ve aynı türde tutarı eşleşen manuel işlem ya da aynı güne ait manuel filo kaydı varsa otomatik yazma durur. Bu koruma bölünmüş veya toplu manuel girişlerin tamamını tanıyamaz. Asıl koruma son manuel kayıt sonrasına konan başlangıç sınırıdır.
- Kullanıcı arayüzünde aktarılan satırların yanında Bangkok saati ve Rentient etiketi yer alır. Kasa üzerinden silme ve düzenleme engellenir. Açık ekran güncel veriyi bir sonraki veri yüklemesinde gösterir.

## İşlem kararları

| Kaynak | Kasa davranışı |
| --- | --- |
| Ana kasa hareketiyle eşleşen `Payment` | THB baz tutarını tam sayı satang olarak kaydeder. Nakit, kredi kartı ve banka transferi ayrılır. |
| Kanıtlanmış `DepositOffset` | Nakit ya da banka depozitosundan gelire geçen tutarı bir kez alır. Fatura tahsilat kanıtı aranır. Banka mahsubunda ayrı fiziksel kasa satırı gerekmez. |
| `Refund` ve tek başına ödeme iptali | İade gideri oluşturur. Kısmi iade kendi tutarıyla gelir. İadenin iptali gelir yönlü ters kayıttır. |
| Aynı işlemde ödeme iptali ve yeni ödeme | Tutar ve rezervasyon eşleşirse daha önce aktarılmış gelirin yöntemini değiştirir. Önceki alındı saklanır. Manuel veya başlangıç öncesi kayıtlar değiştirilmez. |
| Depozito tahsilatı ve normal iadesi, açılış, devir, manuel giriş, çekmeceler arası aktarım, kredi transferi | Gelir oluşturmaz. |
| İşletme gideri | Ayrı anahtar ve başlangıç tarihi olmadan aktarılmaz. İadeler bu anahtara bağlı değildir. |

Ödeme, `CustomerPaymentId` ile tekilleşir. Tekil eşleşme varsa kasa hareketi kimliği de saklanır. Ödeme anındaki yöntem sınıfı kullanılır. `other` türündeki mobil yöntem ancak Rentient'te açıkça tanımlanan `MobileTransferMethodId` ile eşleşirse banka transferine çevrilir. Bilinmeyen yöntem inceleme gerektirir.

Hizmet dağılımı ve uzatma geçmişinden Kiralama, Kiralama Uzatma, Eksik Yakıt Tahsilatı, Ekstra Servis ve Hasar ayrılır. Dağıtılamayan kısım Diğer olur. Tutarlar uyuşmazsa yazma yapılmaz. Plaka ilk gönderim hazırlanırken rezervasyondaki mevcut araçtan okunur. POS ücreti, net tutar ve kümülatif bakiye Kasa'nın mevcut hesaplayıcısından geçer.

**İşletme giderleri kapalı kalacak.** Hazırlanan ilk kapsam, onay süreci tamamlanmış `Posted` durumundaki sınıflandırılmış `OperatingExpense` ödemeleridir. Nakit ve banka desteklenir. Servis Bakım, Yakıt Alım, Su Alım, Nakliye, Kira, Elektrik ve Maaş kategorileri eşlenir. Eşleşmeyen giderler incelemeye ayrılır. Kişisel harcamalar, geri ödemeler, avanslar, gider iptalleri ve diğer masraf kaynakları bu sürümde gönderilmez. Gider düzeltme akışı kararlaştırılmadan bu kanalı açmayın.

## Filo ve mutabakat

Bangkok saatiyle 23.00'te günün ilk görüntüsü alınır. 00.05'te kapanış sonrası ve sonraki yedi gün 04.00'te tekrar hesaplanır. Kesintiden sonra kaçırılan günler tamamlanır. Yeni sürüm yalnızca aynı kaynağın filo kaydını günceller.

`FleetUtilizationCalculator` ve `ReservationUsageReader` fiili kullanım modunda çalışır. İptaller ve sadece planlanmış rezervasyonlar dışarıda kalır. Gün içinde kullanılıp servise giden araç kirada sayılır, arızalı sayısına ikinci kez eklenmez. Başlayan ve biten sayaçlarında gerçek zamanlar kullanılır, motosiklet değişimi yeni bir kiralama gibi sayılmaz. Güvenilir tarihçe bulunmazsa sıfır yazılmaz.

Ödemeler için ilk yedi gün 00.15'te aynı gövdenin alındı özeti tekrar denetlenir. Bu kontrol kayıp alındıları yakalar. İki sistemin gün toplamlarını bağımsız olarak karşılaştırmaz.

## Onay sonrası geçiş hazırlığı

1. Her iki veritabanını yedekleyin. Önce izole kopyalarda `20261227031949_AddDailyCashOutbox` ve `20261227032002_AddRentientReceipts` geçişlerini doğrulayın. Geçişler yalnızca yeni tablolar ve bunların kısıtlarını ekler.
2. Son manuel gelir, iade ve filo günlerini yeniden kontrol edin. Finansal başlangıç en erken 27 Aralık 2026 00.00 Bangkok, filo en erken 28 Aralık 2026 olabilir. Manuel kayıtlar sürmüşse her kanal için daha ileri tarih seçin. Finansal sınır saat dahil uygulanır. Anahtarların sonradan açılması geçmişe dönük taramayı başlatabilir.
3. Aktif kategorilerin tekil olduğunu, özellikle **İade** gider kategorisinin bulunduğunu kontrol edin. Temiz kurulumda İade hazır gelmez. Entegrasyon kendiliğinden kategori oluşturmaz veya değiştirmez.
4. İki uygulamada aynı ayarları gizli yapılandırma üzerinden tanımlayın. Rentient ortam değişkenleri `DailyCash__`, Kasa değişkenleri `Rentient__` öneki kullanır.

| Alan | Değer |
| --- | --- |
| `Enabled` | Genel anahtar, varsayılan kapalı |
| `TenantId`, `BranchId` | Doğrulanmış BKKBIKE ve şube kimlikleri |
| `Secret` | Her iki tarafta aynı, en az 32 karakterlik rastgele gizli değer |
| `PaymentsEnabled`, `FinancialStartUtc` | Gelir kanalı ve UTC başlangıç anı, ISO 8601 ve Z son ekiyle |
| `FleetEnabled`, `FleetStartDate` | Filo kanalı ve Bangkok takvim günü, YYYY-MM-DD |
| `ExpensesEnabled`, `ExpenseStartUtc` | Kapalı, başlangıç değeri boş bırakılır |
| `MobileTransferMethodId` | Yalnız Rentient'te doğrulanmış mobil havale yöntemi varsa |

5. Onaydan sonra önce alıcıyı, sonra göndericiyi devreye alın. Oturum gerektiren `GET /api/integrations/rentient/status` ile alıcı durumunu ve son alındıyı kontrol edin. İlk gün toplam gelir, iadeler, POS, net kasa ve filo sayılarını elle karşılaştırın.

## İşletim ve durdurma

Rentient'te bekleyen ve inceleme isteyen kayıtlar için salt okunur sorgu aşağıdadır.

```sql
SELECT "Id", "PaymentId", "ExpenseId", "FleetDay", "Attempts", "LastError",
       "NextAttemptAt", "DeliveredAt", "NeedsReview"
FROM "DailyCashOutbox"
WHERE "TenantId" = :tenant AND "BranchId" = :branch
  AND ("NeedsReview" OR "DeliveredAt" IS NULL OR "LastError" IS NOT NULL)
ORDER BY "NextAttemptAt"
```

Geçici hatalar 10 saniyeden 6 saate uzayan aralıklarla yeniden denenir. 400, 409, 413 ve 422 inceleme gerektirir. Önce kaynak kimliğini, kategori eşlemesini, manuel kayıtları ve varsa önceki alındıyı karşılaştırın. Sorunu çözmeden yeni kimlik üretmeyin. İnceleme kayıtları için henüz yönetim ekranı yoktur.

Durdurmak için önce Rentient, sonra Kasa genel anahtarını kapatıp servisleri yeniden başlatın. Kuyruk, alındılar ve sahiplik kayıtları korunur. Kasa satırları topluca silinmez. Yeniden açarken başlangıç aralığında ek manuel kayıt olup olmadığını kontrol edin.
