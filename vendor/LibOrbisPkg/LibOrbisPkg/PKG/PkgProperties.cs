using System;

namespace LibOrbisPkg.PKG
{
  /// <summary>
  /// Collection of data to use when building a PKG.
  /// </summary>
  public class PkgProperties
  {
    /// <summary>
    /// The volume type (should be one of the pkg_* types)
    /// </summary>
    public GP4.VolumeType VolumeType;

    /// <summary>
    /// Do not auto-generate sce_sys/keystone (updates must not carry one).
    /// </summary>
    public bool SkipKeystone;

    /// <summary>
    /// Build an update (CATEGORY=gp) the way Sony's orbis-pub-gen does when a base package is
    /// supplied: first/cumulative patch content flags, no license entries, and a link to the
    /// base package through GENERAL_DIGESTS.
    /// </summary>
    public bool IsUpdate;

    /// <summary>
    /// SHA-256 content digest of the base package (GENERAL_DIGESTS slot 0 of the base PKG).
    /// Required when IsUpdate is true.
    /// </summary>
    public byte[] OriginContentDigest;

    /// <summary>Game digest of the base package (GENERAL_DIGESTS slot 1; may be all zeros).</summary>
    public byte[] OriginGameDigest;

    /// <summary>playgo-chunk.dat entry of the base package; updates carry it as app/playgo-chunk.dat.</summary>
    public byte[] OriginPlaygoChunkDat;

    /// <summary>
    /// 36 Character ID for the PKG
    /// </summary>
    public string ContentId;

    /// <summary>
    /// 32 Character Passcode
    /// </summary>
    public string Passcode;

    /// <summary>
    /// The volume timestamp.
    /// </summary>
    public DateTime TimeStamp;

    /// <summary>
    /// 32 Hex Character Entitlement Key (For AC, AL only)
    /// </summary>
    public string EntitlementKey;

    /// <summary>
    /// The creation date/time. Leave as default(DateTime) to disable
    /// </summary>
    public DateTime CreationDate;

    /// <summary>
    /// Set to true to use the creation time in addition to the date
    /// </summary>
    public bool UseCreationTime;

    /// <summary>
    /// The root of the directory tree for the PFS image.
    /// </summary>
    public PFS.FSDir RootDir;

    public static PkgProperties FromGp4(
      GP4.Gp4Project project,
      string projDir,
      bool isUpdate = false,
      byte[] originContentDigest = null,
      byte[] originGameDigest = null,
      byte[] originPlaygoChunkDat = null)
    {
      DateTime CreationDate;
      bool UseCreationTime = false;
      if ((project.volume.Package.CreationDate ?? "") == "")
      {
        CreationDate = default;
      }
      else if (project.volume.Package.CreationDate == "actual_datetime")
      {
        CreationDate = default;
        UseCreationTime = true;
      }
      else
      {
        var split = project.volume.Package.CreationDate.Split(' ');
        UseCreationTime = split.Length == 2; // Date and time specified
        CreationDate = DateTime.Parse(project.volume.Package.CreationDate).ToUniversalTime();
      }
      return new PkgProperties
      {
        ContentId = project.volume.Package.ContentId,
        VolumeType = project.volume.Type,
        Passcode = project.volume.Package.Passcode,
        TimeStamp = project.volume.TimeStamp,
        EntitlementKey = project.volume.Package.EntitlementKey,
        CreationDate = CreationDate,
        UseCreationTime = UseCreationTime,
        RootDir = PFS.PfsProperties.BuildFSTree(project, projDir),
        IsUpdate = isUpdate,
        SkipKeystone = isUpdate,
        OriginContentDigest = originContentDigest,
        OriginGameDigest = originGameDigest,
        OriginPlaygoChunkDat = originPlaygoChunkDat
      };
    }
  }
}
