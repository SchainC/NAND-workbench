// Use the personal usage page's own date controls and export center.
(async function (action, since) {
    const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
    const find = (selector, label) => Array.from(document.querySelectorAll(selector))
        .find(element => element.innerText.trim() === label);
    async function until(read, description) {
        for (let i = 0; i < 55; i++) {
            const result = read();
            if (result) return result;
            await wait(150);
        }
        throw new Error(description);
    }
    const main = document.querySelector('main');
    if (location.origin !== 'https://console.enterprise.trae.cn' || location.pathname !== '/personal/usage' || !main)
        throw new Error('请重新登录 TRAE 企业版');
    async function readUsageTab(label, original) {
        const tab = find('main [role=tab]', label);
        if (!tab || tab.disabled) return null;
        const activate = async el => {
            el.dispatchEvent(new MouseEvent('mousedown', {button:0, bubbles:true}));
            el.click();
            await until(() => el.getAttribute('aria-selected') === 'true', '无法切换' + label);
            await wait(650);
        };
        try {
            await activate(tab);
            const panel = document.getElementById(tab.getAttribute('aria-controls'));
            if (!panel) return null;
            const text = panel.innerText.split('CUE 用量')[0].split('用量明细')[0].trim();
            return text || null;
        } finally {
            const back = find('main [role=tab]', original);
            if (back && back.getAttribute('aria-selected') !== 'true') await activate(back);
        }
    }
    if (action === 'select') {
        const overage = await readUsageTab('超额用量', '基础用量');
        const enterprise = await readUsageTab('企业内置模型', 'TRAE 内置模型');
        const button = find('main button', '近30天');
        if (!button) throw new Error('未找到近 30 天筛选');
        button.click();
        await until(() => button.classList.contains('bg-bg-overlay-l2'), '未能切换至近 30 天');
        await wait(1000);
        const row = await until(() => main.querySelector('.ag-row[row-index="0"]') ||
            (main.innerText.includes('暂无数据') && 'empty'), '未加载用量明细');
        const first = row === 'empty' ? '' : row.innerText;
        return {first, overage, enterprise};
    }
    if (action === 'export') {
        const range = find('main button', '近30天');
        const toolbar = range?.parentElement.parentElement.parentElement;
        const download = Array.from(toolbar?.querySelectorAll('button') || [])
            .find(b => !b.innerText.trim() && b.querySelector('svg'));
        if (!download || download.disabled || !range.classList.contains('bg-bg-overlay-l2'))
            throw new Error('未能确认近 30 天导出按钮');
        const requested = Date.now();
        download.click();
        await until(() => document.body.innerText.includes('文件生成中') ||
            find('[role=status] button','导出中心'), '官网未确认导出，请稍后重试');
        return requested;
    }
    const dialogSelector = '[role=dialog]';
    const old = document.querySelector(dialogSelector);
    if (old) {
        old.querySelector('button').click();
        await until(() => !document.querySelector(dialogSelector), '导出中心无法刷新');
    }
    const menu = await until(() => document.querySelector('aside button[aria-haspopup=menu]'), '未找到个人菜单');
    menu.dispatchEvent(new PointerEvent('pointerdown', {bubbles:true,button:0,pointerType:'mouse'}));
    const center = await until(() => find('[role=menuitem]', '导出中心'), '未找到导出中心');
    center.click();
    await until(() => document.querySelector('[role=dialog] [role=row] [role=gridcell]'), '读取导出任务超时');
    const rows = Array.from(document.querySelectorAll('[role=dialog] [role=row]'));
    const matches = rows.filter(row => {
        const [name, time] = row.innerText.split('\n');
        const delta = Date.parse(time?.replace(' ', 'T') + '+08:00') - since;
        return name === '个人用量明细' && delta >= -5000 && delta <= 30000;
    });
    if (matches.length > 1) throw new Error('同时生成了多份导出，请稍后重试');
    const target = matches[0];
    if (!target) return 'waiting';
    if (target.innerText.includes('失败')) throw new Error('官网生成用量文件失败');
    const button = target.querySelector('button');
    if (!target.innerText.includes('已完成') || !button || button.disabled) return 'waiting';
    button.click();
    return 'downloading';
})
