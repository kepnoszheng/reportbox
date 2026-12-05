using Microsoft.AspNetCore.Mvc;
using ReportBox.Services;

namespace ReportBox.Controllers;

/// <summary>模板库：不会写 SQL 的实施从这里起步。</summary>
public class TemplateController : Controller
{
    private readonly ReportStore _store;
    private readonly MappingStore _mappings;
    public TemplateController(ReportStore store, MappingStore mappings)
    {
        _store = store;
        _mappings = mappings;
    }

    public IActionResult Index()
    {
        ViewBag.Existing = _store.Reports().Select(r => r.Code).ToHashSet();
        ViewBag.Profiles = _mappings.All();
        ViewBag.ProfileId = _mappings.All().FirstOrDefault()?.Id ?? 0;
        return View(TemplateLibrary.All());
    }

    /// <summary>把模板复制成一张新报表，然后跳到设计器改表名。</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Import(string code, int profileId = 0)
    {
        var tpl = TemplateLibrary.All().FirstOrDefault(t => t.Code == code);
        if (tpl == null)
        {
            TempData["Error"] = "模板不存在";
            return RedirectToAction(nameof(Index));
        }

        if (profileId == 0) profileId = _mappings.All().FirstOrDefault()?.Id ?? 0;

        var baseCode = tpl.Code.Replace("tpl-", "");
        var code2 = baseCode;
        var i = 2;
        while (_store.Get(code2) != null) code2 = baseCode + "-" + i++;

        var def = new ReportBox.Models.ReportDef
        {
            Code = code2,
            Name = tpl.Name,
            Category = tpl.Category,
            Description = tpl.Description,
            SourceId = _store.DefaultSource().Id,
            ProfileId = profileId,
            SqlText = tpl.SqlText,
            ParamJson = _store.ParamsJson(tpl.Params),
            IsPublished = false
        };
        _store.Save(def);

        var saved = _store.Get(code2);
        TempData["Success"] = $"已从模板创建「{tpl.Name}」，改好表名后点保存即可。";
        return RedirectToAction("Index", "Design", new { id = saved?.Id ?? 0 });
    }
}
