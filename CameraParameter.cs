using System.Xml.Serialization;

namespace Bonsai.MvCamCtrl
{
    /// <summary>
    /// Represents a single GenICam feature to set on the camera by name, using the
    /// same feature names shown in the MVS client's feature tree (e.g. Gamma, PixelFormat).
    /// </summary>
    [XmlType(Namespace = Constants.XmlNamespace)]
    public class CameraParameter
    {
        public string Name { get; set; }

        public string Value { get; set; }

        public override string ToString()
        {
            return Name + " = " + Value;
        }
    }
}
