namespace LaptopTracker.Models
{
    // Handover-level document attachment (PDF/JPG/PNG), e.g. the "Rhenus handover protocol".
    // The file lives outside wwwroot under AttachmentStoragePath (config), so only metadata is
    // stored here. Mirrors the ReturnDevicePhoto / WicStockDevicePhoto shape; adding this type to
    // the DbContext's Audited set gives upload (Create) and delete (HardDelete) audit rows.
    public class HandoverAttachment
    {
        public int Id { get; set; }
        public int HandoverId { get; set; }
        public Handover Handover { get; set; } = null!;
        public string StoredFileName { get; set; } = string.Empty;  // unique name on disk (GUID.ext)
        public string OriginalFileName { get; set; } = string.Empty; // display name
        public string ContentType { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string UploadedByKid { get; set; } = string.Empty;
        public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    }
}
