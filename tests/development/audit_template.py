"""Register a template with the requested native control as its target."""
import ctypes as c


def style_target(name, attrs):
    if 'ItemContainerStyle=' not in attrs:
        return name
    return {
        'ItemsControl': 'TextBlock', 'TreeView': 'TreeItem', 'DataGrid': 'DataGridRow',
        'TabView': 'TabItem', 'NavigationView': 'TabItem', 'MenuBar': 'ContentPresenter',
        'ToolBar': 'ContentPresenter', 'ListView': 'ListItem', 'ComboBox': 'ListItem'
    }[name]


class Resource(c.Structure):
    _fields_ = [('uri', c.c_char_p), ('utf8', c.c_char_p), ('length', c.c_size_t)]


def register_template(native, app, kind, diagnostic):
    presenter = 'ItemsPresenter' if kind == 'ItemsControl' else 'ContentPresenter'
    if kind in ('TextBox', 'PasswordBox'):
        presenter = 'Border'
    xml = (f'<ControlTemplate xmlns="urn:sunfleck:v1" Class="Audit.Face" '
           f'Namespace="urn:audit" TargetType="{kind}"><{presenter}/></ControlTemplate>').encode()
    entry = Resource(b'audit-face.fleck', xml, len(xml))
    status = native.ui_app_register_fleck_resources(app, c.byref(entry), c.c_size_t(1), c.byref(diagnostic))
    assert status == 0, diagnostic.message.decode()
