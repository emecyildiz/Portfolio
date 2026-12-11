using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Portfolio.Middleware;

namespace Portfolio.TagHelpers;

// Only explicitly opted-in Razor scripts may receive the response nonce.
[HtmlTargetElement("script", Attributes = "csp-nonce")]
public sealed class CspNonceTagHelper : TagHelper
{
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = null!;

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        output.Attributes.RemoveAll("csp-nonce");
        output.Attributes.SetAttribute("nonce", SecurityHeadersMiddleware.RequireNonce(ViewContext.HttpContext));
    }
}
