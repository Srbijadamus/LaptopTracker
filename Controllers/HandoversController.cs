using System.Text.Json;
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

        // POST /Handovers/DeleteAttachment/5
        [HttpPost]
        public async Task<IActionResult> DeleteAttachment(int id)
        {
            var attachment = await _context.HandoverAttachments.FindAsync(id);
            if (attachment == null) return NotFound();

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


