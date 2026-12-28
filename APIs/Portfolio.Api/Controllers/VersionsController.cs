using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Portfolio.Api.Models.Dto;
using Portfolio.Api.Services;
using Portfolio.Api.Models;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Portfolio.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/portfolios/{portfolioId}/versions")]
public class VersionsController : ControllerBase
{
    private readonly IVersionService _versionService;
    private readonly ILocaleValidator _localeValidator;
    private readonly ICurrentUserProvider _currentUser;
    private readonly ILogger<VersionsController> _logger;
    private readonly Portfolio.Api.Data.AppDbContext _context;

    public VersionsController(
        IVersionService versionService,
        ILocaleValidator localeValidator,
        ICurrentUserProvider currentUser,
        ILogger<VersionsController> logger,
        Portfolio.Api.Data.AppDbContext context)
    {
        _versionService = versionService;
        _localeValidator = localeValidator;
        _currentUser = currentUser;
        _logger = logger;
        _context = context;
    }

    // Ownership is enforced globally by PortfolioOwnershipFilter; per-controller helper removed.

    /// <summary>
    /// Get version history for a portfolio
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetVersionHistory(string portfolioId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var history = await _versionService.GetVersionHistoryAsync(portfolioId);
        return Ok(history);
    }

    /// <summary>
    /// Get details of a specific version
    /// </summary>
    [HttpGet("{versionId}")]
    public async Task<IActionResult> GetVersion(string portfolioId, int versionId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var version = await _versionService.GetVersionAsync(versionId);
        if (version == null || version.PortfolioId != portfolioId)
        {
            return NotFound(new { error = "Version not found" });
        }

        // Parse the snapshot as a dictionary of raw JSON strings
        var localeContent = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(version.LocaleSnapshot) && version.LocaleSnapshot != "{}")
        {
            using var doc = JsonDocument.Parse(version.LocaleSnapshot);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                localeContent[prop.Name] = prop.Value.GetRawText();
            }
        }

        var detail = new VersionDetail
        {
            Id = version.Id,
            VersionNumber = version.VersionNumber,
            Status = version.Status,
            Label = version.Label,
            ChangeDescription = version.ChangeDescription,
            LocaleContent = localeContent,
            CreatedAt = version.CreatedAt,
            PublishedAt = version.PublishedAt,
            IsCurrentPublished = version.IsCurrentPublished,
            CreatorName = version.Creator?.Email ?? "Unknown"
        };

        return Ok(detail);
    }

    /// <summary>
    /// Create a new version (snapshot of current state)
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> CreateVersion(string portfolioId, [FromBody] CreateVersionRequest request)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        try
        {
            var version = await _versionService.CreateVersionAsync(portfolioId, userId, request);

            return CreatedAtAction(nameof(GetVersion), 
                new { portfolioId, versionId = version.Id }, 
                new
                {
                    version.Id,
                    version.VersionNumber,
                    version.Status,
                    version.Label,
                    version.CreatedAt
                });
        }
        catch (Exception ex) when (ex is not Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            _logger.LogError(ex, "Error creating version for portfolio {PortfolioId}", portfolioId);
            return StatusCode(500, new { error = "Failed to create version" });
        }
    }

    /// <summary>
    /// Update a portfolio version's locale content (for draft/staged versions)
    /// </summary>
    [HttpPut("{versionId}/locales/{language}")]
    public async Task<IActionResult> UpdateVersionLocale(string portfolioId, int versionId, string language, [FromBody] UpdateLocaleRequest request)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        try
        {
            var success = await _versionService.UpdateVersionLocaleAsync(versionId, language, request.ContentJson);
            if (!success)
            {
                return NotFound(new { error = "Version not found or cannot be updated" });
            }

            return Ok(new { message = "Version locale updated successfully" });
        }
        catch (Exception ex) when (ex is not Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            _logger.LogError(ex, "Error updating version locale for version {VersionId}", versionId);
            return StatusCode(500, new { error = "Failed to update version locale" });
        }
    }

    /// <summary>
    /// Publish a version (make it live)
    /// </summary>
    [HttpPost("{versionId}/publish")]
    public async Task<IActionResult> PublishVersion(string portfolioId, int versionId, [FromBody] PublishVersionRequest request)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        if (!request.Confirmed)
        {
            return BadRequest(new { error = "Confirmation required to publish" });
        }

        try
        {
            var version = await _versionService.PublishVersionAsync(versionId, userId);
            if (version == null)
            {
                return NotFound(new { error = "Version not found" });
            }

            return Ok(new
            {
                message = "Version published successfully",
                version.Id,
                version.VersionNumber,
                version.PublishedAt
            });
        }
        catch (Exception ex) when (ex is not Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            _logger.LogError(ex, "Error publishing version {VersionId}", versionId);
            return StatusCode(500, new { error = "Failed to publish version" });
        }
    }

    /// <summary>
    /// Stage a version for preview
    /// </summary>
    [HttpPost("{versionId}/stage")]
    public async Task<IActionResult> StageVersion(string portfolioId, int versionId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var version = await _versionService.StageVersionAsync(versionId);
        if (version == null)
        {
            return NotFound(new { error = "Version not found" });
        }

        return Ok(new
        {
            message = "Version staged successfully",
            version.Id,
            version.VersionNumber,
            version.Status
        });
    }

    /// <summary>
    /// Unstage a version
    /// </summary>
    [HttpPost("{versionId}/unstage")]
    public async Task<IActionResult> UnstageVersion(string portfolioId, int versionId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var success = await _versionService.UnstageVersionAsync(versionId);
        if (!success)
        {
            return NotFound(new { error = "Version not found or not staged" });
        }

        return Ok(new { message = "Version unstaged successfully" });
    }

    /// <summary>
    /// Soft delete an unpublished version (Draft or Staged). Published versions cannot be deleted.
    /// </summary>
    [HttpDelete("{versionId}")]
    public async Task<IActionResult> DeleteVersion(string portfolioId, int versionId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var version = await _versionService.GetVersionAsync(versionId);
        if (version == null || version.PortfolioId != portfolioId)
        {
            return NotFound(new { error = "Version not found" });
        }

        if (version.Status == VersionStatus.Published || version.IsCurrentPublished)
        {
            return BadRequest(new { error = "Published versions cannot be deleted" });
        }

        var success = await _versionService.SoftDeleteVersionAsync(versionId);
        if (!success)
        {
            return BadRequest(new { error = "Failed to delete version" });
        }

        return Ok(new { message = "Version deleted" });
    }

    /// <summary>
    /// Get all staged versions for preview
    /// </summary>
    [HttpGet("staged")]
    public async Task<IActionResult> GetStagedVersions(string portfolioId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var stagedVersions = await _versionService.GetStagedVersionsAsync(portfolioId);
        
        var result = stagedVersions.Select(v => new
        {
            v.Id,
            v.VersionNumber,
            v.Status,
            v.Label,
            v.ChangeDescription,
            v.CreatedAt,
            CreatorName = v.Creator?.Email ?? "Unknown"
        });

        return Ok(result);
    }

    /// <summary>
    /// Copy a version (published or otherwise) to a new draft version
    /// </summary>
    [HttpPost("{versionId}/copy")]
    public async Task<IActionResult> CopyVersionToNew(string portfolioId, int versionId)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        try
        {
            var newVersion = await _versionService.CopyVersionAsync(versionId, userId);
            if (newVersion == null)
            {
                return NotFound(new { error = "Version not found" });
            }

            return Ok(new
            {
                message = "Version copied successfully",
                newVersion.Id,
                newVersion.VersionNumber,
                newVersion.Status
            });
        }
        catch (Exception ex) when (ex is not Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            _logger.LogError(ex, "Error copying version {VersionId}", versionId);
            return StatusCode(500, new { error = "Failed to copy version" });
        }
    }

    /// <summary>
    /// Validate locale content without saving
    /// </summary>
    [HttpPost("validate")]
    public async Task<IActionResult> ValidateLocale(string portfolioId, [FromBody] ValidateLocaleRequest request)
    {
        var userId = _currentUser.GetUserId(HttpContext);
        if (userId == Guid.Empty)
        {
            return Unauthorized(new { error = "Authentication required" });
        }

        // Ownership validated by global filter

        var result = _localeValidator.ValidateLocale(request.ContentJson, request.Language);
        return Ok(result);
    }
}
