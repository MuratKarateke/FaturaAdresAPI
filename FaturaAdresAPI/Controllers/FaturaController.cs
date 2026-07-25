using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using FaturaAdresAPI.Models;

namespace FaturaAdresAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class FaturaController : ControllerBase
    {
        private readonly FaturaYonetimDbContext _context;

        public FaturaController(FaturaYonetimDbContext context)
        {
            _context = context;
        }

        [HttpPost("yukle")]
        public async Task<IActionResult> FaturaYukle(IFormFile dosya)
        {
            // Dosya boş kontrol
            if (dosya == null || dosya.Length == 0)
                return BadRequest("Lütfen geçerli bir dosya seçiniz.");

            // ========== 1. PDF'den metin çıkarma ==========
            string TumMetin = "";
            try
            {
                using (MemoryStream stream = new MemoryStream())
                {
                    await dosya.CopyToAsync(stream);
                    stream.Position = 0;
                    // PdfPig kullanarak PDF dosyasını açıyoruz
                    using PdfDocument belge = PdfDocument.Open(stream);
                    foreach (Page sayfa in belge.GetPages())
                    {
                        // Sayfa boşsa veya metin içermiyorsa atla
                        if (sayfa?.Text != null)
                        {
                            TumMetin += sayfa.Text + " ";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // PDF açılamadıysa veya okunamadıysa hata döndür
                return BadRequest($"PDF dosyası okunamadı: {ex.Message}. Dosyanın geçerli bir PDF olduğundan emin olunuz.");
            }

            // ========== 1.5 Metni Kontrol Et ==========
            // Eğer PDF resim tabanlıysa veya seçilemez metin içeriyorsa uyarı ver
            if (string.IsNullOrWhiteSpace(TumMetin))
            {
                return BadRequest("PDF dosyasından metin çıkarılamadı. Lütfen metin içeren bir PDF dosyası yükleyiniz. " +
                                 "(Resim tabanlı PDF'ler desteklenmemektedir. OCR gereklidir.)");
            }

            // ========== 2. Veritabanından ilçe listesi alma ==========
            // Tüm ilçeleri memo'ya alıyoruz (tekrarlayan veritabanı sorgulamaktan kaçınmak için)
            List<TblIlceler> ilceler = _context.TblIlcelers.ToList();

            // ========== 3. Metni normalize etme ==========
            // Metni normalize ediyoruz:
            // - Diakritikleri kaldırıyoruz (Ü->U, ş->s gibi)
            // - Büyük harfe çeviriyoruz
            // - Adres eki kelimeleri (Cadde, Sokak vb) çıkarıyoruz
            // - Fazla boşlukları temizliyoruz
            string metinNorm = NormalizeForSearch(TumMetin);

            // ========== 4. Metin tokenları oluşturma ==========
            // Metni kelimelere ayırıyoruz (sadece harflerden oluşan parçalar)
            // Bu, ilçe adlarının kelimeleriyle eşleştirme yapmamızı sağlar
            string[] metinTokens = Regex.Matches(metinNorm, @"\p{L}+")
                                   .Cast<Match>()
                                   .Select(m => m.Value)
                                   .ToArray();

            string? bulunanIlce = null;
            double bestScore = 0;

            // ========== 5. ADRES Alanı Yakınında Arama ==========
            // Faturalarda "ADRES" yazısı varsa, onun yakınında ilçe adı aratıyoruz
            // Bu, çoğu faturada adres bölümünün belirli bir bölümde olduğundan yararlanır
            if (metinNorm.Contains("ADRES"))
            {
                int windowBefore = 50;      // ADRES'ten 50 karakter öncesi
                int windowAfter = 150;      // ADRES'ten 150 karakter sonrası
                int index = metinNorm.IndexOf("ADRES");
                
                while (index != -1 && string.IsNullOrWhiteSpace(bulunanIlce))
                {
                    // ADRES etrafından bir pencere kesiyoruz
                    int start = Math.Max(0, index - windowBefore);
                    int length = Math.Min(windowBefore + windowAfter + 5, metinNorm.Length - start);
                    string context = metinNorm.Substring(start, length);

                    // Veritabanındaki her ilçeyi kontrol ediyoruz
                    foreach (TblIlceler ilce in ilceler)
                    {
                        if (string.IsNullOrWhiteSpace(ilce.IlceAdi))
                            continue;

                        // İlçe adının tüm varyasyonlarını (ana ad, yedek ad, P adresi) toplayıyoruz
                        List<string> aliases = new List<string> { ilce.IlceAdi };
                        if (!string.IsNullOrWhiteSpace(ilce.YedekAdi)) 
                            aliases.Add(ilce.YedekAdi);
                        if (!string.IsNullOrWhiteSpace(ilce.PAdres)) 
                            aliases.Add(ilce.PAdres);

                        // Her varyasyonu normalize ediyoruz
                        string[] aliasesNorm = aliases.Select(a => NormalizeForSearch(a)).Distinct().ToArray();

                        // ADRES bölgesinde ilçe adını arıyoruz
                        foreach (string a in aliasesNorm)
                        {
                            if (string.IsNullOrWhiteSpace(a) || a.Length < 3) 
                                continue;
                            
                            // Boşluk kontrolü yaparak kesin eşleşme arıyoruz
                            // Örn: "TUT" → "ADIYAMAN" içinde yanlışlıkla bulunmasını engelliyoruz
                            if (context.Contains(" " + a + " ") || 
                                context.Contains(" " + a) || 
                                context.EndsWith(a))
                            {
                                bulunanIlce = ilce.IlceAdi;
                                bestScore = 100;  // ADRES yakınında bulunan = en yüksek güven
                                break;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(bulunanIlce))
                            break;
                    }

                    if (!string.IsNullOrWhiteSpace(bulunanIlce))
                        break;

                    // Diğer ADRES bulunuşlarını da kontrol et
                    index = metinNorm.IndexOf("ADRES", index + 1);
                }
            }

            // ========== 6. Üç Aşamalı Genel Arama (ADRES bulunmadıysa) ==========
            if (string.IsNullOrWhiteSpace(bulunanIlce))
            {
                // --- AŞAMA 1: Tam Kelime Eşleşmesi (en yüksek güven) ---
                // Word boundary ile ilçe adını arıyoruz (sadece tam kelimeler)
                foreach (TblIlceler ilce in ilceler)
                {
                    if (string.IsNullOrWhiteSpace(ilce.IlceAdi))
                        continue;

                    List<string> aliases = new List<string>();
                    aliases.Add(ilce.IlceAdi);
                    if (!string.IsNullOrWhiteSpace(ilce.YedekAdi)) 
                        aliases.Add(ilce.YedekAdi);
                    if (!string.IsNullOrWhiteSpace(ilce.PAdres)) 
                        aliases.Add(ilce.PAdres);

                    string[] aliasesNorm = aliases.Select(a => NormalizeForSearch(a)).Distinct().ToArray();

                    foreach (string a in aliasesNorm)
                    {
                        // Kısa kelimeleri (4 karakterden az) atlıyoruz (hatalı eşleşme riski)
                        if (string.IsNullOrWhiteSpace(a) || a.Length < 4) 
                            continue;
                        
                        // Regex word boundary kullanarak tam kelime arıyoruz
                        // Örn: "SEYHAN" bulur ama "SEYHANDA" bulur (TAM kelime olmalı)
                        string pattern = @"\b" + Regex.Escape(a) + @"\b";
                        if (Regex.IsMatch(metinNorm, pattern))
                        {
                            double score = 100;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bulunanIlce = ilce.IlceAdi;
                            }
                        }
                    }

                    // Eğer tam eşleşme bulduysak diğer ilçeleri kontrol etmeye gerek yok
                    if (bestScore == 100)
                        break;
                }

                // --- AŞAMA 2: Uzun Substring Eşleşmesi (orta güven) ---
                // Kısa olmayan (5+ karakter) ilçe adı substring'i içinde aradığımız metin
                if (bestScore < 95)
                {
                    foreach (TblIlceler ilce in ilceler)
                    {
                        if (string.IsNullOrWhiteSpace(ilce.IlceAdi))
                            continue;

                        List<string> aliases = new List<string>();
                        aliases.Add(ilce.IlceAdi);
                        if (!string.IsNullOrWhiteSpace(ilce.YedekAdi)) 
                            aliases.Add(ilce.YedekAdi);
                        if (!string.IsNullOrWhiteSpace(ilce.PAdres)) 
                            aliases.Add(ilce.PAdres);

                        string[] aliasesNorm = aliases.Select(a => NormalizeForSearch(a)).Distinct().ToArray();

                        foreach (string a in aliasesNorm)
                        {
                            // Minimum 5 karakter arıyoruz (çok kısa substring'lerden kaçınmak için)
                            if (string.IsNullOrWhiteSpace(a) || a.Length < 5) 
                                continue;
                            
                            if (metinNorm.Contains(a))
                            {
                                double score = 95;
                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    bulunanIlce = ilce.IlceAdi;
                                }
                            }
                        }

                        // Eğer uzun substring bulduysak, diğer aşamaya geçmeyiz
                        if (bestScore >= 95)
                            break;
                    }
                }

                // --- AŞAMA 3: Fuzzy Matching (son çare, en düşük güven) ---
                // Tam eşleşme olmasa da benzemiş kelime tokenları arıyoruz
                if (bestScore < 85)
                {
                    foreach (TblIlceler ilce in ilceler)
                    {
                        if (string.IsNullOrWhiteSpace(ilce.IlceAdi))
                            continue;

                        List<string> aliases = new List<string>();
                        aliases.Add(ilce.IlceAdi);
                        if (!string.IsNullOrWhiteSpace(ilce.YedekAdi)) 
                            aliases.Add(ilce.YedekAdi);
                        if (!string.IsNullOrWhiteSpace(ilce.PAdres)) 
                            aliases.Add(ilce.PAdres);

                        string[] aliasesNorm = aliases.Select(a => NormalizeForSearch(a)).Distinct().ToArray();

                        foreach (string a in aliasesNorm)
                        {
                            if (string.IsNullOrWhiteSpace(a) || a.Length < 5) 
                                continue;
                            
                            // İlçe adını kelimelere bölerek her birini metinde ararız
                            string[] aliasTokens = Regex.Matches(a, @"\p{L}+")
                                                   .Cast<Match>()
                                                   .Select(m => m.Value)
                                                   .ToArray();
                            
                            if (aliasTokens.Length == 0) 
                                continue;

                            // Her kelimeyi metin tokenlarında tam olarak arıyoruz
                            foreach (string aliasToken in aliasTokens)
                            {
                                // Minimum 5 karakter gerekli (kısa kelimelerde yanlış eşleşme riski)
                                if (aliasToken.Length >= 5 && metinTokens.Contains(aliasToken))
                                {
                                    double score = 90;
                                    if (score > bestScore)
                                    {
                                        bestScore = score;
                                        bulunanIlce = ilce.IlceAdi;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // ========== 7. Sonuç Kontrolü ==========
            // Eğer hiç eşleşme bulunamadıysa veya skor çok düşükse "Bulunamadı" dönersiniz
            if (bestScore < 70)
                bulunanIlce = "Adres Bulunamadı";

            // ========== 8. Bulunan İlçeye Ait İl ve Şube Bilgisini Alma ==========
            // Bulunan ilçe adından hareketle, hizmet bölgesi ve ili buluyoruz
            string bulunanIlceKey = (bulunanIlce ?? "").Trim().ToUpper();
            
            TblHizmetbolgeleri? hizmetBolgesi = _context.TblHizmetbolgeleris
                .FirstOrDefault(h => !string.IsNullOrWhiteSpace(h.IlceAdi) && 
                                     h.IlceAdi.Trim().ToUpper() == bulunanIlceKey);

            int? atanacakSubeId = hizmetBolgesi?.SubeId;

            TblIlceler? ilceBilgisi = _context.TblIlcelers
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.IlceAdi) && 
                                     x.IlceAdi.Trim().ToUpper() == bulunanIlceKey);

            // İlçe bulunmuşsa, ona ait ili buluyoruz
            TblIller? ilBilgisi = ilceBilgisi != null
                ? _context.TblIllers.FirstOrDefault(i => i.Id == ilceBilgisi.IlId)
                : null;

            string ilAdi = ilBilgisi?.IlAdi ?? "Bilinmiyor";

            // ========== 9. Veritabanına Fatura Kaydı Ekleme ==========
            try
            {
                TblFaturalar yeniKayit = new TblFaturalar
                {
                    FaturaNo = dosya.FileName,
                    AdresMetni = $"{bulunanIlce}/{ilAdi}",
                    AtananSubeId = atanacakSubeId,
                    KayitTarihi = DateTime.Now
                };

                _context.TblFaturalars.Add(yeniKayit);
                await _context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                // Veritabanı işlemi başarısız olursa hata döndür
                return StatusCode(500, $"Fatura kaydı veritabanına eklenemedi: {ex.Message}");
            }

            // ========== 10. Başarılı Yanıt Dönerme ==========
            return Ok(new
            {
                FaturaAdi = dosya.FileName,
                TespitEdilenAdres = $"{bulunanIlce}/{ilAdi}",
                AtananSube = atanacakSubeId,
                Durum = "Başarılı",
                Score = bestScore
            });
        }

        // ========== Metin Normalizasyonu ==========
        /// <summary>
        /// Metni arama için hazır hale getiriyor:
        /// 1. Diakritikleri kaldırır (Ü→U, ş→s, ç→c vb.)
        /// 2. Tüm harfleri büyüğe çevirir
        /// 3. Adres eki kelimeleri çıkarır (Cadde, Sokak, Mahalle vb.)
        /// 4. Fazla boşlukları temizler
        /// </summary>
        private static string NormalizeForSearch(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            // Adım 1: Diakritikleri kaldır
            string withoutDiacritics = RemoveDiacritics(input);
            // Adım 2: Büyük harfe çevir
            string upper = withoutDiacritics.ToUpperInvariant();

            // Adım 3: Gereksiz adres eklerini kaldır
            // Bu kelimeler ilçe adında olmayıp, adres tarifinde kullanılır
            upper = Regex.Replace(upper, @"\b(MAHALLE(SI)?|MH\.?|MAH\.?|CADDE|CAD\.?|CD\.?|SOKAK|SOK\.?|SK\.?|CAD|KMH|K\.MH)\b", " ");

            // Adım 4: Fazla boşlukları temizle
            string collapsed = Regex.Replace(upper, @"\s+", " ").Trim();
            return collapsed;
        }

        // ========== Diakritik Kaldırma ==========
        /// <summary>
        /// Türkçe karakterleri İngilizce eşdeğerlerine dönüştürür.
        /// Örn: Ü→U, ş→s, ç→c, ğ→g, ı→i, ö→o
        /// Unicode FormD ayrıştırmasını kullanarak yapar.
        /// </summary>
        private static string RemoveDiacritics(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            // FormD: Karakteri base + combining marks olarak ayrıştırır
            string normalized = text.Normalize(NormalizationForm.FormD);
            StringBuilder sb = new StringBuilder();
            
            foreach (char ch in normalized)
            {
                // Combining mark'ları (diakritikleri) atlıyoruz
                UnicodeCategory uc = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (uc != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }
            
            // FormC: Sonucu tekrar bileşik forma dönüştürürüz
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }
    }
}
