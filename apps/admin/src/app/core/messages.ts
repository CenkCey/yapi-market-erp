export const PASSWORD_REASON: Record<string, string> = {
  TooShort: 'Çok kısa.',
  TooLong: 'Çok uzun (en çok 128 karakter).',
  TooCommon: 'Çok yaygın bir şifre.',
  ContainsUserName: 'Kullanıcı adınızı içeremez.',
  SameAsCurrent: 'Mevcut şifreyle aynı olamaz.',
};
export const passwordReason = (r: string) => PASSWORD_REASON[r] ?? 'Şifre politikasına uymuyor.';
