# Yapı Market ERP — Kullanım Kılavuzu

Bu kılavuz, uygulamayı **rolüne göre** nasıl kullanacağını anlatır. Web uygulaması masa başı (mağaza ofisi, depo bilgisayarı), mobil uygulama reyon ve depo içinde telefonla kullanılır.

Ekran görüntüleri demo verisiyle alınmıştır. Mobil görüntüler uygulamanın 390 px genişliğindeki tarayıcı önizlemesidir; kurulu iOS/Android uygulaması aynı ekranları gösterir.

## İçindekiler

1. [Temel kavramlar](#1-temel-kavramlar)
2. [Roller ve yetkiler](#2-roller-ve-yetkiler)
3. [Giriş ve hesap](#3-giriş-ve-hesap)
4. [Web: Yönetici](#4-web-yönetici)
5. [Web: Satın alma](#5-web-satın-alma)
6. [Web: Depo personeli](#6-web-depo-personeli)
7. [Web: Reyon (raf) personeli](#7-web-reyon-raf-personeli)
8. [Web: Satış personeli](#8-web-satış-personeli)
9. [Mobil: Reyon personeli](#9-mobil-reyon-personeli)
10. [Mobil: Depo personeli](#10-mobil-depo-personeli)
11. [Mobil: Yönetici](#11-mobil-yönetici)
12. [Uçtan uca iş akışları](#12-uçtan-uca-iş-akışları)
13. [Sık sorulanlar](#13-sık-sorulanlar)

---

## 1. Temel kavramlar

| Kavram | Anlamı |
|---|---|
| **Ürün ailesi ve varyant (SKU)** | Bir ürün ailesinin (ör. "Portland Çimento") her boyut/ambalaj çeşidi ayrı bir varyanttır. Stok varyant bazında tutulur. |
| **Ürün No (VariantId)** | Her varyantın sayısal numarası (ör. `10002`). Mobilde ürün **yalnızca bu numarayla** sorgulanır; barkod/QR okutma yoktur. |
| **Raf stoğu / Depo stoğu** | Mağaza satış alanındaki ve arka depodaki stok ayrı izlenir. |
| **Asgari seviye** | Stok bu değere eşit veya altına inince sistem otomatik talep üretir. |
| **İkmal talebi (iç talep)** | Raf stoğu asgariye düşünce depodan rafa mal istemek için otomatik açılan talep. |
| **Satın alma talebi** | Depo stoğu asgariye düşünce tedarikçiden mal istemek için otomatik açılan talep. |
| **Satın alma siparişi (SAS)** | Onaylanan satın alma talebinin seçilen tedarikçiye verilen siparişe dönüşmüş hali. |
| **Mal kabul** | Siparişle gelen malın depoda teslim alınıp stoğa işlenmesi. |
| **Stok hareketi** | Her stok değişimi silinemez bir kayıt olarak tutulur. Geçmiş hareketler asla üzerine yazılmaz. |
| **Simüle satış** | Satış girişi stoğu düşürür; ödeme, kasa veya fatura yoktur. |

## 2. Roller ve yetkiler

Beş rol vardır. Bir kullanıcıya bir veya daha fazla rol verilebilir; yetkiler role göre sabittir.

| Yetki | Yönetici | Satın alma | Depo | Reyon | Satış |
|---|:-:|:-:|:-:|:-:|:-:|
| Ürün, kategori, raf, stok ve hareketleri **görme** | ✔ | ✔ | ✔ | ✔ | ✔ |
| Katalog **değiştirme** (ürün, kategori, raf) | ✔ | | | | |
| Açılış stoğu girme | ✔ | | | | |
| Tedarikçi yönetimi | ✔ | ✔ | | | |
| Satın alma talebini düzenleme, reddetme, siparişe çevirme | ✔ | ✔ | | | |
| Siparişi eksik kapatma | ✔ | | | | |
| Mal kabul onaylama | ✔ | | ✔ | | |
| İkmal talebini hazırlama, bekletme, sevk etme | ✔ | | ✔ | | |
| İkmal talebi miktarını değiştirme / iptal (henüz hazırlanmadıysa) | ✔ | | | ✔ | |
| Rafta teslim alma | ✔ | | | ✔ | |
| Eksik teslim farkını çözme, kalan miktarı iptal (Kalanı iptal et) | ✔ | | | | |
| Raf sayımı yapma | ✔ | | | ✔ | |
| Depo sayımı yapma | ✔ | | ✔ | | |
| Sayım farkını onaylama / reddetme | ✔ | | | | |
| Satış girişi | ✔ | | | | ✔ |
| Satış iptali | ✔ | | | | |
| Raporlar | ✔ | ✔ | | | |
| Kullanıcı yönetimi, denetim kaydı | ✔ | | | | |
| Tüm destek taleplerini görme | ✔ | | | | |
| Kendi destek talebini açma | ✔ | ✔ | ✔ | ✔ | ✔ |

Yetkin olmayan sayfalar menüde görünmez. Menüde görünmeyen bir işleme doğrudan gitmeye çalışırsan sistem reddeder.

## 3. Giriş ve hesap

### Web

`/giris` adresinde kullanıcı adı ve şifreyle giriş yapılır. Yönetici yeni bir hesap açtıysa ilk girişte **şifre değiştirmen istenir**.

![Web giriş ekranı](img/web/manager/giris-ekrani.png)

- Çok sayıda hatalı denemeden sonra hesap kısa süre kilitlenir.
- Şifre değiştirme: kenar çubuğunun altındaki hesap menüsü, ardından **Şifre**.
- Sağ üstteki düğme açık/koyu temayı değiştirir.

### Mobil

Uygulamayı açınca aynı kullanıcı adı ve şifreyle giriş yapılır.

<img src="img/mobile/giris-ekrani.png" alt="Mobil giriş ekranı" width="200">

Giriş ekranında "sunucu adresi yapılandırılmadı" uyarısı çıkarsa uygulama yöneticiniz tarafından kurulmamış demektir; bunu yöneticiye bildirin.

---

## 4. Web: Yönetici

Yönetici her ekrana erişir. Günlük işin merkezi **Panel**'dir.

### Panel

Kartlara tıklayınca ilgili liste açılır. "Sizin işiniz" etiketi senin onayını bekleyen işleri gösterir.

![Yönetici paneli](img/web/manager/panel.png)

- **Onay bekleyen tedarik**: otomatik açılmış satın alma talepleri.
- **Açık iç ikmal**: depodan rafa bekleyen talepler.
- **Beklenen mal kabul**: yoldaki siparişler.
- **Kritik raf / depo ürünleri**: asgari seviyenin altındaki varyant sayısı.
- **Bugünkü satışlar (simüle)**.
- **Acil işler**: çözülmesi gereken teslim farkları gibi öğeler.
- Sağ üstteki **Varyant No ile Git** kutusuna Ürün No yazıp Enter'a basarak doğrudan ürün sayfasına gidersin.

### Ürünler, kategoriler, raflar

![Ürünler](img/web/manager/urunler.png)

- **Ürünler**: ürün ailelerini ve varyantları listeler. Arama, kategori ve durum filtresi vardır. Bir varyantı açınca stok durumunu, raf atamasını, tedarikçilerini ve öznitelikleri görür ve düzenlersin. Kullanımdan kalkan varyant silinmez, **pasife alınır**.
- **Kategoriler**: ürün gruplarını ve her kategoriye ait öznitelikleri (renk, boyut vb.) yönetir.
- **Raflar**: mağazadaki raf adreslerini ve hangi varyantın hangi rafta durduğunu yönetir.

![Raflar](img/web/manager/raflar.png)

### Tedarikçiler

Bir varyantın birden çok tedarikçisi olabilir. Her siparişte tek tedarikçi seçilir.

![Tedarikçiler](img/web/manager/tedarikciler.png)

### Stok

![Stok durumu](img/web/manager/stok-bakiyeleri.png)

- **Stok durumu**: varyant başına raf ve depo miktarı, rezerve ve taahhüt edilen miktarlar, asgari seviye.
- **Stok hareketleri**: tüm giriş/çıkış/transfer/düzeltme kayıtları. Kayıtlar değiştirilemez.
- **Açılış stoğu**: sisteme ilk geçişte mevcut stoğu belge olarak girer ve kaydeder (yalnızca yönetici).
- **Sayımlar**: sayım belgeleri. Başkasının yaptığı sayımın farkını **onayla** veya **reddet**. Kendi yaptığın sayımı kendin onaylayamazsın.

![Stok hareketleri](img/web/manager/stok-hareketleri.png)

### İkmal talepleri ve teslimler

![İkmal talepleri](img/web/manager/ikmal-talepleri.png)

- **İkmal talepleri**: depodan rafa istenen mallar ve durumları.
- **Teslimler**: depodan sevk edilmiş, rafta teslim alınmayı bekleyenler. Menüdeki rozet, işlem bekleyen sayısını gösterir. Eksik gelen teslimin farkını burada **depoya iade** veya **zayi yaz** olarak çözersin.

![Teslimler](img/web/manager/teslimler.png)

### Tedarik

![Satın alma talepleri](img/web/manager/tedarik-talepleri.png)

- **Satın alma talepleri**: depo stoğu asgariye düşünce otomatik açılır. Önerilen miktarı ve tedarikçiyi düzenler, sonra **Siparişe dönüştür** dersin; onay ve sipariş tek adımdır. Reddedebilirsin.
- **Satın alma siparişleri**: onaylanan siparişler. Bir sipariş açıkken **Mal kabul** ile depodaki teslimi işlersin. Siparişin kalanını almayacaksan yalnızca yönetici **eksik kapatabilir**.

![Satın alma siparişleri](img/web/manager/satin-alma-siparisleri.png)

### Satış

![Satış girişi](img/web/manager/yeni-satis.png)

- **Satış girişi**: Ürün No ve adet girilir, kaydedilince raf stoğu düşer. Ödeme ve fatura yoktur.
- **Satışlar**: geçmiş satışlar. Yalnızca yönetici satış **iptal** eder; iptal stoğu geri verir ve kayıt kalır.
- **Raporlar**: satış raporları.

![Raporlar](img/web/manager/raporlar.png)

### Yönetim

![Kullanıcılar](img/web/manager/kullanicilar.png)

- **Kullanıcılar**: kullanıcı oluştur, rol ata, pasife al, şifre sıfırla. Sıfırlanan şifre ilk girişte değiştirilir.
- **Denetim kaydı**: kullanıcı, rol ve katalog değişikliklerinin silinemez kaydı. Olay türü, varlık, kullanıcı ve tarihe göre filtrelenir. Stok geçmişi burada değil, Stok hareketleri ve ilgili talep ekranlarında görünür.

![Denetim kaydı](img/web/manager/denetim.png)

### Destek

Yazılım sağlayıcıya sorun veya talep iletmek için **Destek** ekranından yeni talep açılır; yanıtlar aynı talepte görünür. Yönetici, şirketteki tüm talepleri görür; diğer roller yalnızca kendi taleplerini.

---

## 5. Web: Satın alma

Satın alma rolü şunları görür ve yapar: katalog ve stok ekranlarını okuma, **tedarikçi yönetimi**, **satın alma talepleri** ve siparişler, **raporlar**.

Tipik gün:

1. **Panel** > "Onay bekleyen tedarik" kartı.
2. **Tedarik > Satın alma talepleri**: talebi aç, miktarı kontrol et, tedarikçiyi seç.
3. **Siparişe dönüştür**: sistem seçilen tedarikçiye satın alma siparişini oluşturur.
4. **Satın alma siparişleri**: yoldaki siparişleri izle; teslim, depo personelince mal kabulle kapatılır.
5. Tedarikçi bilgisini **Tedarikçiler**'den güncelle.

Satın alma rolü siparişi eksik kapatamaz ve mal kabul onaylayamaz.

## 6. Web: Depo personeli

![Depo paneli](img/web/warehouse/panel.png)

Depo personeli: **ikmal taleplerini hazırlar ve sevk eder**, **sipariş mal kabulünü onaylar**, **depo sayımı** yapar.

![Depo ikmal talepleri](img/web/warehouse/ikmal-talepleri.png)

1. **Stok > İkmal talepleri**: açık talebi aç, **Hazırla** düğmesine bas. Miktar kilitlenir ve depo stoğundan rezerve edilir. Hazırlanmaya başlayan talebi reyon artık değiştiremez.
2. Mal eksikse talebi **Beklemeye al** veya **kısmi sevk** et; kalan miktar açık kalır.
3. Sevk edince talep **Teslimler**'e düşer ve rafta teslim alınmayı bekler.
4. **Tedarik > Satın alma siparişleri > Mal kabul**: gelen mal sipariş kalemleriyle karşılaştırılır; **Kabulü onayla** denince depo stoğu artar. Aynı mal kabul iki kez onaylanamaz.
5. **Stok > Sayımlar**: depo sayımı oluştur ve gönder. Farkı yönetici onaylar.

![Depo teslimler](img/web/warehouse/teslimler.png)

![Depo stok durumu](img/web/warehouse/stok-bakiyeleri.png)

## 7. Web: Reyon (raf) personeli

![Reyon paneli](img/web/shelf/panel.png)

Reyon personeli: **otomatik ikmal taleplerini izler ve gerekirse miktarını düzenler**, **sevkiyatı rafta teslim alır**, **raf sayımı** yapar.

![Reyon ikmal talepleri](img/web/shelf/ikmal-talepleri.png)

- Raf stoğu asgariye düşünce sistem talebi **kendisi açar** (varsayılan miktarla). Talep *oluşturuldu* durumundayken miktarı değiştirebilir veya iptal edebilirsin; depo hazırlamaya başlayınca bu kapanır.
- Sevk gelince **Teslim al**: gelen miktarı gir. Eksik gelirse fark yöneticiye çözülmek üzere düşer.
- **Sayımlar**: raf sayımı oluştur, sayılan miktarları gir, gönder.

![Reyon sayımlar](img/web/shelf/sayimlar.png)

## 8. Web: Satış personeli

Satış personeli **Satış girişi** yapar ve katalog/stoğu **okur**. Menüde diğer işlemler görünmez.

1. **Satış girişi** > Ürün No'yu yaz, adedi gir, kaydet. Raf stoğu düşer.
2. Raf stoğu asgariye inerse ikmal talebi otomatik açılır; satış personelinin ek bir işlemi yoktur.
3. Satış iptali gerekiyorsa yöneticiye başvurulur.

Sağ üstteki **Varyant No ile Git** kutusu ürünün raf ve depo stoğunu hızla gösterir.

---

## 9. Mobil: Reyon personeli

Alt gezinme çubuğunda **Ana · Talep · Ürün · Teslim · Sayım** vardır.

### Ana ekran

<img src="img/mobile/shelf/ana.png" alt="Reyon ana ekran" width="200">

Üstte üç kart: **Kritik raf ürünü**, **Açık talep**, **Bekleyen teslimat**. Kartlara dokunmak ilgili listeyi açar. Altta büyük **Ürün No gir** düğmesi vardır. "Yenile" ile veriyi güncellersin.

### Ürün sorgulama

**Ürün** sekmesinden ya da **Ürün No gir** düğmesinden numarayı yaz.

<img src="img/mobile/shelf/sorgula.png" alt="Ürün No gir" width="200"> <img src="img/mobile/shelf/sorgula-urun.png" alt="Ürün detayı" width="200">

Sonuç ekranı ürün adını, SKU'yu, birim fiyatı, raf ve depo stoğunu ve asgari seviyeyi gösterir. Raf stoğu asgarinin altındaysa uyarı rozeti çıkar.


### Talepler ve teslim alma

<img src="img/mobile/shelf/talepler.png" alt="Talepler" width="200">

- **Talep**: rafın açık ikmal talepleri. Talebi açıp *oluşturuldu* durumundaki miktarı değiştirebilir veya iptal edebilirsin.
- **Teslim**: depodan sevk edilenler. Talebi aç, gelen miktarı gir ve **teslim al**. Eksik varsa farkı gir; yönetici çözer.

### Sayım

<img src="img/mobile/shelf/sayim.png" alt="Sayım" width="200">

**Sayım** sekmesinden yeni sayım başlat, Ürün No ile varyantı bul, sayılan miktarı gir, gönder. Fark yöneticinin onayına gider.

Mobilde ağ yoksa işlem yapılamaz; uygulama çevrimdışı çalışmaz. İşlemin kaydedildiğinden emin olmak için ekrandaki onay iletisini bekle.

## 10. Mobil: Depo personeli

Alt çubukta **Ana · Talep · Ürün · Sayım** vardır.

<img src="img/mobile/warehouse/ana.png" alt="Depo ana ekran" width="200">

- **Ana**: **Kritik depo ürünü** ve **Beklenen mal kabul** sayıları.
- **Ürün**: Ürün No ile depo ve raf stoğunu sorgulama.
- **Talep**: ikmal taleplerini görme.
- **Sayım**: depo sayımı. Depo personeli depo stoğunu sayar; raf stoğunu saymaz.

Rafta teslim alma depo rolünün işi değildir; **Teslim** sekmesi görünmez. Hazırlama, sevk ve mal kabul onayı **web** üzerinden yapılır.

## 11. Mobil: Yönetici

<img src="img/mobile/manager/ana.png" alt="Yönetici ana ekran" width="200">

Yönetici, reyon ve depo ekranlarının hepsini mobilde kullanabilir. Özellikle sahada **ürün sorgulama**, **ikmal talebi durumu** ve **sayım** için pratiktir. Onay, rapor, kullanıcı ve katalog yönetimi webde yapılır.

<img src="img/mobile/manager/talepler.png" alt="Yönetici talepler" width="200">

---

## 12. Uçtan uca iş akışları

### 12.1 Rafta mal azaldı: ikmal

1. Bir varyantın raf stoğu asgari seviyeye eşit veya altına iner (satış, sayım farkı vb.).
2. Sistem **otomatik ikmal talebi** açar: *oluşturuldu*. Aynı varyant için aynı anda tek açık talep olur.
3. Reyon personeli isterse miktarı düzenler veya iptal eder (yalnızca bu aşamada).
4. Depo personeli **hazırlar** (Hazırla): miktar kilitlenir, depo stoğu rezerve edilir. Mal yetmiyorsa talep **Beklemeye al** ile bekletilebilir veya **kısmi sevk** edilir.
5. Depo **sevk eder**: stok depodan "yolda"ya geçer.
6. Reyon personeli rafta **teslim alır**: raf stoğu artar, talep *tamamlandı*.
7. Eksik geldiyse fark yöneticiye düşer: **depoya iade** veya **zayi yaz**.

### 12.2 Depoda mal azaldı: satın alma

1. Depo stoğu asgariye iner. Rafa verilmeyi bekleyen ikmal taahhütleri de ihtiyaca hesaba katılır.
2. Sistem **satın alma talebi** açar: *onay bekliyor*.
3. Yönetici veya satın alma personeli miktarı ve **tedarikçiyi** düzenler ve **Siparişe dönüştür** der; onay ve sipariş tek adımdır.
4. Mal gelince depo personeli sipariş üzerinde **mal kabul** onaylar; depo stoğu artar. Kısmi teslimde sipariş *kısmen teslim alındı* kalır.
5. Kalanı hiç gelmeyecekse yönetici siparişi **eksik kapatır**; kalan miktar artık "yolda" sayılmaz.

### 12.3 Sayım

1. Reyon (raf) veya depo personeli kendi alanının sayımını açar, miktarları girer ve gönderir.
2. Yönetici farkı inceler ve **onaylar** (stok düzeltme hareketi oluşur) veya **reddeder**.
3. Kendi sayımını kendin onaylayamazsın. Tüm düzeltmeler stok hareketlerinde iz bırakır.

### 12.4 Satış

1. Yönetici veya satış personeli **Satış girişi**ne Ürün No ve adet girer.
2. Raf stoğu düşer. Yetersiz stokta kayıt reddedilir; eksiye düşülemez.
3. Raf asgariye indiyse 12.1 başlar.
4. Yönetici gerekirse satışı iptal eder; stok geri gelir, iptal kaydı kalır.

### 12.5 İlk kurulum (yönetici)

1. Kategorileri, ürün ailelerini, varyantları, rafları ve tedarikçileri tanımla.
2. Her varyant için asgari seviyeyi, ikmal varsayılan miktarını ve tedarikçilerini gir.
3. **Açılış stoğu** belgesiyle mevcut stoğu gir ve kaydet.
4. **Kullanıcılar**'dan personeli ve rollerini oluştur; ilk girişte şifrelerini değiştirir.

## 13. Sık sorulanlar

**Barkod okutabilir miyim?** Hayır. Ürün, sayısal Ürün No ile aranır.

**Menüde bir sayfa göremiyorum.** O sayfa rolünün yetkisinde değildir (bkz. [Roller ve yetkiler](#2-roller-ve-yetkiler)). Gerekirse yöneticiden rol iste.

**Yanlış yaptığım bir stok hareketini silebilir miyim?** Hayır. Hareketler silinmez; düzeltme için ters bir kayıt (sayım farkı veya iptal) oluşur.

**Aynı işlemi iki kez gönderirsem?** Mal kabul ve transfer gibi işlemler tekrar gönderilse bile bir kez uygulanır; ekrandaki sonucu bekle.

**İki kişi aynı talebi aynı anda değiştirirse?** İlk kaydeden kazanır; ikincisi "başka biri değiştirdi" uyarısı alır ve yenileyip tekrar dener.

**Sorunu kime bildiririm?** **Destek** ekranından talep aç.
