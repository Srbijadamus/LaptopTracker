using System.Text.Json;
using System.IO.Compression;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using LaptopTracker.Data;
using LaptopTracker.Models;
using LaptopTracker.Services;

namespace LaptopTracker.Controllers
{
    public class HandoversController : Controller
    {
        private readonly LaptopTrackerDbContext _context;
        private readonly ICurrentUser _currentUser;
        private readonly IConfiguration _config;

        public HandoversController(LaptopTrackerDbContext context, ICurrentUser currentUser, IConfiguration config)
        {
            _context = context;
            _currentUser = currentUser;
            _config = config;
        }

        // GET /Handovers
        public async Task<IActionResult> Index()
        {
            var countryFilter = HttpContext.Session.GetString("CountryFilter");
            var countryLocations = LaptopTracker.Helpers.LocationList.GetLocationsByCountry(countryFilter);

            var query = _context.Handovers.Include(h => h.Devices).AsQueryable();
            if (countryLocations != null)
                query = query.Where(h => countryLocations.Contains(h.Location));

            var handovers = await query
                .OrderByDescending(h => h.Date)
                .ToListAsync();
            return View(handovers);
        }

        // GET /Handovers/Create?source=ReturnDevices&ids=1&ids=2
        [HttpGet]
        public async Task<IActionResult> Create([FromQuery] string source, [FromQuery] int[] ids)
        {
            if (ids == null || ids.Length == 0)
                return RedirectToAction(nameof(Index));

            var devices = await LoadDevicesAsync(source, ids);
            if (!devices.Any())
                return RedirectToAction(nameof(Index));

            ViewData["Source"] = source;
            ViewData["Ids"] = ids;
            ViewData["Devices"] = devices;
            return View(new Handover { Date = DateTime.Now });
        }

        // POST /Handovers/Create
        [HttpPost]
        public async Task<IActionResult> Create(
            string name, string kid, string location, string? signature,
            string source, int[] ids)
        {
            var deviceInfos = await LoadDevicesAsync(source, ids);

            var handover = new Handover
            {
                Name = name?.Trim() ?? string.Empty,
                Kid = kid?.Trim() ?? string.Empty,
                Location = location?.Trim() ?? string.Empty,
                Date = DateTime.Now,
                Signature = string.IsNullOrWhiteSpace(signature) ? null : signature,
                Devices = deviceInfos.Select(d => new HandoverDevice
                {
                    DeviceId = d.Id,
                    DeviceType = source ?? string.Empty,
                    SerialNumber = d.SerialNumber,
                    WorkOrder = d.WorkOrder
                }).ToList()
            };

            _context.Handovers.Add(handover);

            // Handing a WIC Stock device over books it out of the WIC Bestand. Soft delete is the
            // same mechanism WicStockController.Delete uses, so the device leaves the stock list
            // (Index filters !IsDeleted), stays visible and restorable in Archive, and the audit
            // engine records it as SoftDelete. LoadDevicesAsync already skips deleted rows, so a
            // second handover of the same device finds no device to hand over.
            if (source == "WicStock" && deviceInfos.Count > 0)
            {
                var handedOverIds = deviceInfos.Select(d => d.Id).ToList();
                var stockDevices = await _context.WicStockDevices
                    .Where(d => handedOverIds.Contains(d.Id) && !d.IsDeleted)
                    .ToListAsync();

                foreach (var stockDevice in stockDevices)
                {
                    stockDevice.IsDeleted = true;
                    stockDevice.DeletedAt = DateTime.UtcNow;
                }
            }

            // A Return Device that is handed over leaves the Returns list by switching to the
            // HandedOver status (the Index filter excludes it). The row is untouched otherwise —
            // no soft delete, so it stays in the database and remains restorable/searchable.
            // The audit engine records the Status change; the explicit entries below add the
            // handover ID so the change is traceable back to this handover.
            var handedOverReturns = new List<(ReturnDevice Device, string OldStatus)>();
            if (source == "ReturnDevices" && deviceInfos.Count > 0)
            {
                var handedOverIds = deviceInfos.Select(d => d.Id).ToList();
                var returnDevices = await _context.ReturnDevices
                    .Where(d => handedOverIds.Contains(d.Id) && !d.IsDeleted)
                    .ToListAsync();

                foreach (var d in returnDevices)
                {
                    if (d.Status == ReturnDeviceStatus.HandedOver) continue;
                    handedOverReturns.Add((d, d.Status.ToString()));
                    d.Status = ReturnDeviceStatus.HandedOver;
                }
            }

            await _context.SaveChangesAsync();

            if (handedOverReturns.Count > 0)
            {
                foreach (var (device, oldStatus) in handedOverReturns)
                {
                    _context.AuditLogs.Add(new AuditLog
                    {
                        Kid         = _currentUser.Kid ?? "ANONYMOUS",
                        Action      = "HandedOver",
                        EntityName  = nameof(ReturnDevice),
                        EntityId    = device.Id.ToString(),
                        EntityLabel = device.SerialNumber,
                        Changes     = JsonSerializer.Serialize(new
                        {
                            oldStatus,
                            newStatus  = ReturnDeviceStatus.HandedOver.ToString(),
                            handoverId = handover.Id
                        }),
                        Source      = "Web",
                        IpAddress   = HttpContext.Connection.RemoteIpAddress?.ToString(),
                        Route       = HttpContext.Request.Path.Value,
                        RequestId   = HttpContext.TraceIdentifier
                    });
                }
                await _context.SaveChangesAsync();
            }

            return RedirectToAction(nameof(Details), new { id = handover.Id });
        }

        // GET /Handovers/Details/5
        public async Task<IActionResult> Details(int id)
        {
            var handover = await _context.Handovers
                .Include(h => h.Devices)
                .Include(h => h.Attachments)
                .FirstOrDefaultAsync(h => h.Id == id);
            if (handover == null) return NotFound();

            // Lines written before the WorkOrder snapshot exists have NULL here. Resolve those from
            // the live source row so a re-print still shows the Work Order; IgnoreQueryFilters finds
            // sources that were soft-deleted by the handover. A source that is gone stays empty.
            await FillMissingWorkOrdersAsync(handover.Devices);

            // Only the uploader (within 24h) or an attachment admin may delete; the view uses this
            // set to hide the delete button for everyone else.
            ViewData["DeletableAttachmentIds"] = handover.Attachments
                .Where(CanDeleteAttachment)
                .Select(a => a.Id)
                .ToHashSet();

            return View(handover);
        }

        /// <summary>
        /// Fills WorkOrder on handover lines that have no snapshot (created before the column
        /// existed) from the live source row, including soft-deleted ones. Nothing is written back.
        /// </summary>
        private async Task FillMissingWorkOrdersAsync(List<HandoverDevice> devices)
        {
            var pending = devices.Where(d => string.IsNullOrWhiteSpace(d.WorkOrder)).ToList();
            if (pending.Count == 0) return;

            var byType = pending.GroupBy(d => d.DeviceType).ToDictionary(g => g.Key, g => g.Select(d => d.DeviceId).ToList());
            var resolved = new Dictionary<(string Type, int Id), string?>();

            void Add(string type, List<(int Id, string? WorkOrder)> rows)
            {
                foreach (var row in rows) resolved[(type, row.Id)] = row.WorkOrder;
            }

            if (byType.TryGetValue("ReturnDevices", out var returnIds))
                Add("ReturnDevices", await _context.ReturnDevices.IgnoreQueryFilters()
                    .Where(d => returnIds.Contains(d.Id))
                    .Select(d => new ValueTuple<int, string?>(d.Id, d.WorkOrder))
                    .ToListAsync());

            if (byType.TryGetValue("WicStock", out var wicIds))
                Add("WicStock", await _context.WicStockDevices.IgnoreQueryFilters()
                    .Where(d => wicIds.Contains(d.Id))
                    .Select(d => new ValueTuple<int, string?>(d.Id, d.WorkOrder))
                    .ToListAsync());

            // LoanerDevice has no Work Order field, so its lines stay empty by design.
            foreach (var line in pending)
            {
                if (resolved.TryGetValue((line.DeviceType, line.DeviceId), out var workOrder))
                    line.WorkOrder = workOrder;
            }
        }

        private async Task<List<DeviceSelectionInfo>> LoadDevicesAsync(string? source, int[]? ids)
        {
            if (ids == null || ids.Length == 0) return new List<DeviceSelectionInfo>();

            var idList = ids.ToList();

            if (source == "ReturnDevices")
            {
                return await _context.ReturnDevices
                    .Where(d => idList.Contains(d.Id) && !d.IsDeleted)
                    .Select(d => new DeviceSelectionInfo { Id = d.Id, SerialNumber = d.SerialNumber, DeviceType = d.DeviceType, WorkOrder = d.WorkOrder })
                    .ToListAsync();
            }
            if (source == "LoanerDevices")
            {
                return await _context.LoanerDevices
                    .Where(d => idList.Contains(d.Id) && !d.IsDeleted)
                    .Select(d => new DeviceSelectionInfo { Id = d.Id, SerialNumber = d.SerialNumber, DeviceType = d.DeviceType })
                    .ToListAsync();
            }
            if (source == "WicStock")
            {
                return await _context.WicStockDevices
                    .Where(d => idList.Contains(d.Id) && !d.IsDeleted)
                    .Select(d => new DeviceSelectionInfo { Id = d.Id, SerialNumber = d.SerialNumber, DeviceType = d.DeviceType, WorkOrder = d.WorkOrder })
                    .ToListAsync();
            }
            return new List<DeviceSelectionInfo>();
        }

        // POST /Handovers/UploadAttachment/5  (multipart/form-data, field "file")
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UploadAttachment(int id, IFormFile? file)
        {
            var handover = await _context.Handovers.FindAsync(id);
            if (handover == null) return NotFound();

            if (file == null || file.Length == 0)
            {
                TempData["StatusMessage"] = "No file selected. / Keine Datei ausgewählt.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".pdf" or ".jpg" or ".jpeg" or ".png"))
            {
                TempData["StatusMessage"] = "Only PDF, JPG or PNG files are allowed. / Nur PDF-, JPG- oder PNG-Dateien sind erlaubt.";
                return RedirectToAction(nameof(Details), new { id });
            }

            const long maxBytes = 20 * 1024 * 1024;
            if (file.Length > maxBytes)
            {
                TempData["StatusMessage"] = "File exceeds the 20 MB limit. / Datei überschreitet das 20-MB-Limit.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var dir = _config["AttachmentStoragePath"];
            if (string.IsNullOrWhiteSpace(dir))
            {
                TempData["StatusMessage"] = "Attachment storage is not configured. / Ablage für Anhänge ist nicht konfiguriert.";
                return RedirectToAction(nameof(Details), new { id });
            }

            Directory.CreateDirectory(dir);

            var storedName = Guid.NewGuid().ToString("N") + ext;
            var fullPath = Path.Combine(dir, storedName);
            await using (var fs = new FileStream(fullPath, FileMode.Create))
                await file.CopyToAsync(fs);

            var mime = ext switch
            {
                ".pdf"            => "application/pdf",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png"            => "image/png",
                _                 => "application/octet-stream"
            };

            _context.HandoverAttachments.Add(new HandoverAttachment
            {
                HandoverId       = id,
                StoredFileName   = storedName,
                OriginalFileName = Path.GetFileName(file.FileName),
                ContentType      = mime,
                SizeBytes        = file.Length,
                UploadedByKid    = _currentUser.Kid ?? "ANONYMOUS",
                UploadedAt       = DateTime.UtcNow
            });
            await _context.SaveChangesAsync(); // engine logs the Create audit row

            return RedirectToAction(nameof(Details), new { id });
        }

        // GET /Handovers/DownloadAttachment/5
        [HttpGet]
        public async Task<IActionResult> DownloadAttachment(int id)
        {
            var attachment = await _context.HandoverAttachments.FindAsync(id);
            if (attachment == null) return NotFound();

            var dir = _config["AttachmentStoragePath"];
            var fullPath = Path.Combine(dir ?? string.Empty, attachment.StoredFileName);
            if (!System.IO.File.Exists(fullPath)) return NotFound();

            _context.AuditLogs.Add(new AuditLog
            {
                Kid         = _currentUser.Kid ?? "ANONYMOUS",
                Action      = "AttachmentView",
                EntityName  = nameof(HandoverAttachment),
                EntityId    = id.ToString(),
                EntityLabel = attachment.OriginalFileName,
                Source      = "Web",
                IpAddress   = HttpContext.Connection.RemoteIpAddress?.ToString(),
                Route       = HttpContext.Request.Path.Value,
                RequestId   = HttpContext.TraceIdentifier
            });
            await _context.SaveChangesAsync();

            return PhysicalFile(fullPath, attachment.ContentType, attachment.OriginalFileName);
        }

        // A handover attachment is evidence: only its uploader (within 24h) or a Kid listed in
        // "AttachmentAdminKids" may delete it. The same rule gates the delete button in the view.
        private bool CanDeleteAttachment(HandoverAttachment a)
        {
            var kid = _currentUser.Kid;
            if (string.IsNullOrEmpty(kid)) return false;

            var admins = _config.GetSection("AttachmentAdminKids").GetChildren()
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrEmpty(v))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (admins.Contains(kid)) return true;
            return string.Equals(a.UploadedByKid, kid, StringComparison.OrdinalIgnoreCase)
                && a.UploadedAt >= DateTime.UtcNow.AddHours(-24);
        }

        // POST /Handovers/DeleteAttachment/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteAttachment(int id)
        {
            var attachment = await _context.HandoverAttachments.FindAsync(id);
            if (attachment == null) return NotFound();

            if (!CanDeleteAttachment(attachment))
                return new ContentResult
                {
                    StatusCode = 403,
                    ContentType = "text/plain",
                    Content = "Only the uploader (24h) or an admin can delete."
                };

            var dir = _config["AttachmentStoragePath"];
            if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(attachment.StoredFileName))
            {
                var fullPath = Path.Combine(dir, attachment.StoredFileName);
                if (System.IO.File.Exists(fullPath)) System.IO.File.Delete(fullPath);
            }

            var handoverId = attachment.HandoverId;
            _context.HandoverAttachments.Remove(attachment);
            await _context.SaveChangesAsync(); // engine logs the HardDelete audit row

            return RedirectToAction(nameof(Details), new { id = handoverId });
        }

        // GET /Handovers/DownloadAll/5 — ZIP with an HTML report + all attachments.
        [HttpGet]
        public async Task<IActionResult> DownloadAll(int id)
        {
            var handover = await _context.Handovers
                .Include(h => h.Devices)
                .Include(h => h.Attachments)
                .FirstOrDefaultAsync(h => h.Id == id);
            if (handover == null) return NotFound();

            await FillMissingWorkOrdersAsync(handover.Devices);

            var wo = LaptopTracker.Helpers.HandoverPrintHeading.WorkOrders(handover.Devices.Select(d => d.WorkOrder))
                     ?? $"Handover{handover.Id}";
            var safeWo = string.Concat(wo.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            var zipName = $"Handover_{safeWo}_{handover.Date:yyyyMMdd}.zip";

            var lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            bool en = lang == "en";
            string T(string de, string enStr) => en ? enStr : de;
            string H(string? s) => System.Net.WebUtility.HtmlEncode(s ?? string.Empty);

            var rows = new System.Text.StringBuilder();
            foreach (var d in handover.Devices)
            {
                rows.Append("<tr>");
                rows.Append($"<td style='padding:4px 12px 4px 0'>{H(d.SerialNumber)}</td>");
                rows.Append($"<td style='padding:4px 12px 4px 0'>{H(d.WorkOrder)}</td>");
                rows.Append($"<td style='padding:4px 12px 4px 0'>{H(d.Ritm)}</td>");
                rows.Append("</tr>");
            }

            var signature = !string.IsNullOrWhiteSpace(handover.Signature)
                ? $"<img src='{handover.Signature}' style='max-height:150px;border:1px solid #ccc;border-radius:4px;background:#fff' />"
                : T("Keine Unterschrift erfasst.", "No signature captured.");

            var html = "<!DOCTYPE html><html><head><meta charset='utf-8' /></head>" +
                       $"<body style='font-family:Arial,Helvetica,sans-serif;color:#1a1a1a'>" +
                       $"<h2>{T("Übergabe", "Handover")} {H(wo)}</h2>" +
                       "<table style='font-size:14px'>" +
                       $"<tr><td style='padding:4px 12px 4px 0;color:#666'>{T("Empfänger", "Recipient")}</td><td>{H(handover.Name)}</td></tr>" +
                       $"<tr><td style='padding:4px 12px 4px 0;color:#666'>KID</td><td>{H(handover.Kid)}</td></tr>" +
                       $"<tr><td style='padding:4px 12px 4px 0;color:#666'>{T("Standort", "Location")}</td><td>{H(handover.Location)}</td></tr>" +
                       $"<tr><td style='padding:4px 12px 4px 0;color:#666'>{T("Datum", "Date")}</td><td>{handover.Date:dd/MM/yyyy HH:mm}</td></tr>" +
                       "</table>" +
                       "<table style='border-collapse:collapse;font-size:14px;margin-top:12px'>" +
                       "<thead><tr>" +
                       $"<th style='padding:6px 12px;border-bottom:1px solid #ccc;text-align:left'>{T("Seriennummer", "Serial Number")}</th>" +
                       $"<th style='padding:6px 12px;border-bottom:1px solid #ccc;text-align:left'>{T("Work Order", "Work Order")}</th>" +
                       $"<th style='padding:6px 12px;border-bottom:1px solid #ccc;text-align:left'>RITM</th>" +
                       "</tr></thead><tbody>" + rows.ToString() + "</tbody></table>" +
                       $"<h3 style='margin-top:16px'>{T("Unterschrift", "Signature")}</h3>{signature}" +
                       "</body></html>";

            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var htmlEntry = zip.CreateEntry($"Handover_{safeWo}.html");
                using (var entryStream = htmlEntry.Open())
                using (var writer = new StreamWriter(entryStream, System.Text.Encoding.UTF8))
                    writer.Write(html);

                var attachDir = _config["AttachmentStoragePath"];
                foreach (var a in handover.Attachments)
                {
                    var fullPath = Path.Combine(attachDir ?? string.Empty, a.StoredFileName);
                    if (!System.IO.File.Exists(fullPath)) continue;

                    var entry = zip.CreateEntry(a.OriginalFileName);
                    using var entryStream = entry.Open();
                    using var fileStream = System.IO.File.OpenRead(fullPath);
                    fileStream.CopyTo(entryStream);
                }
            }

            _context.AuditLogs.Add(new AuditLog
            {
                Kid         = _currentUser.Kid ?? "ANONYMOUS",
                Action      = "HandoverDownloadAll",
                EntityName  = nameof(Handover),
                EntityId    = id.ToString(),
                EntityLabel = handover.Name,
                Changes     = JsonSerializer.Serialize(new { zipName, attachmentCount = handover.Attachments.Count }),
                Source      = "Web",
                IpAddress   = HttpContext.Connection.RemoteIpAddress?.ToString(),
                Route       = HttpContext.Request.Path.Value,
                RequestId   = HttpContext.TraceIdentifier
            });
            await _context.SaveChangesAsync();

            return File(ms.ToArray(), "application/zip", zipName);
        }

        [HttpPost]
        public async Task<IActionResult> Delete(int id)
        {
            var handover = await _context.Handovers.FindAsync(id);
            if (handover != null)
            {
                _context.Handovers.Remove(handover);
                await _context.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Index));
        }
    }
}


