using LmpCommon.Enums;
using LmpCommon.Xml;
using System;

namespace Server.Settings.Definition
{
    [Serializable]
    public class WarpSettingsDefinition
    {
        [XmlComment(Value = "Specify the warp Type. Values: None, Subspace, Shared (LunaCoop: one shared clock, everyone warps together)")]
        public WarpMode WarpMode { get; set; } = WarpMode.Shared;
    }
}
