import { test } from '@playwright/test';
import { checkPage, hasCreds, login, SKIP_MSG } from './helpers';

test.skip(!hasCreds, SKIP_MSG);

const pages: [string, string][] = [
  ['/urunler', 'Ürünler'],
  ['/stok', 'Stok durumu'],
  ['/stok/hareketler', 'Stok hareketleri'],
  ['/stok/acilis', 'Açılış stoğu'],
  ['/panel', 'Operasyon paneli'],
  ['/stok?belowMinimum=shelf', 'Stok durumu'],
  ['/stok?belowMinimum=warehouse&gorunum=ayrintili', 'Stok durumu'],
  ['/tedarikciler', 'Tedarikçiler'],
  ['/tedarik/talepler', 'Satın alma talepleri'],
  ['/tedarik/siparisler', 'Satın alma siparişleri'],
  ['/stok/ikmal', 'İkmal talepleri'],
  ['/satis', 'Satışlar'],
];

for (const [path, heading] of pages) {
  test(`${path} smoke`, async ({ page }) => {
    const problems = await login(page);
    await page.goto(path);
    await checkPage(page, problems, heading);
  });
}

test('/urunler/<id> smoke', async ({ page }) => {
  const problems = await login(page);
  await page.goto('/urunler');
  await page.locator('a.product-link').first().click();
  await page.waitForURL(/\/urunler\/\d+/);
  await checkPage(page, problems, /\S/);
});
