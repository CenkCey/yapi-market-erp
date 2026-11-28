# Yapı Market ERP - mobil (Ionic Angular + Capacitor)

Raf görevlisi uygulaması: giriş + VariantId ile ürün sorgulama (M01-M08'in ilk dilimi). Barkod/QR/kamera yok.

## API adresi
`src/environments/environment.ts` içindeki `apiBaseUrl` mutlaka cihazdan erişilebilen **https** adresi olmalıdır
(örn. `https://erp.example.com`). Varsayılan boştur; localhost kullanılmaz (fiziksel cihazda localhost telefonun kendisidir).
Boş veya https olmayan değerde giriş ekranı "Sunucu adresi ayarlanmamış" uyarısı gösterir ve istek atmaz.
TLS doğrulaması hiçbir yerde kapatılmaz.

## Oturum / token
Token'lar yalnızca bellekte tutulur (`MemoryTokenStore`); uygulama kapanınca oturum biter. localStorage,
sessionStorage ve Preferences kullanılmaz. Kalıcı güvenli depo (Keychain/Keystore) için onaylı bir Capacitor
eklentisi gerekir; `TokenStore` arayüzü arkasında değiştirilecektir.

## Komutlar
`npm run build`, `npm test -- --no-watch`. Native iOS/Android projeleri henüz eklenmedi (`cap add` sonraki adım).
