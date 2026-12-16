"""统一读取仓库声明的预发布版本，避免各验证入口独立猜测版本。"""
from pathlib import Path
import xml.etree.ElementTree as ET

props = ET.parse(Path(__file__).resolve().parents[1] / "Directory.Build.props")
version = props.findtext(".//VersionPrefix") + "-" + props.findtext(".//VersionSuffix")
