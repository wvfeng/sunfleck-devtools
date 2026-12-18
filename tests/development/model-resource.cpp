// Link with the matching Core static library, using its src and include directories.
#include "fleck.h"
#include <cassert>
#include <stdexcept>

int main()
{
    for (std::string name : {"Desktop", "Example::Models::Desktop", "Example.Models.Desktop"}) {
        fleck::Page page;
        ui_fleck_diagnostic diagnostic{};
        const std::string alias = name == "Desktop" ? "Model='Desktop'" :
            name.find("::") != std::string::npos ? "Model='vm:Desktop' xmlns:vm='cpp-namespace:Example::Models'" :
            "xmlns:vm='clr-namespace:Example.Models' Model='vm:Desktop'";
        const std::string xml = "<Window xmlns='urn:sunfleck:v1' " + alias + "><Grid/></Window>";
        assert(fleck::parse(xml, page, diagnostic));
        assert(page.model == name);
        assert(page.model_text == xml.substr(page.model_offset, page.model_text.size()));
        const auto data = fleck::compile_components(page);
        assert(fleck::read_components(data).model == name);
        page.model = "N::" + std::string(509, 'A');
        assert(fleck::read_components(fleck::compile_components(page)).model == page.model);
        page.model += "B";
        try {
            (void)fleck::compile_components(page);
            return 1;
        } catch (const std::range_error&) {}
    }
    assert(!fleck::valid_binding_name(std::string(65, 'a')));
    return 0;
}
